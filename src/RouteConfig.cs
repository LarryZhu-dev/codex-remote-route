// Local model routing for the built-in and saved custom providers.
// Keep original UTF-8 bytes (including the BOM) and never serialize the configuration.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RemoteRoute
{
    internal sealed class RouteException : Exception
    {
        public RouteException(string message) : base(message) { }
    }

    internal sealed class RoutePlan
    {
        public string Issue = "";
        public string Provider = "other";
        public string EffectiveProvider = "other";
        public string ProviderEdit = "";
        public string CredentialStore = "unknown";
        public bool NeedsChanges;
        public string Prefix = "", Suffix = "";
        public bool HadTable;
        internal byte[] SourceDigest;
    }

    internal sealed class LoginPlan
    {
        public string Issue = "";
        public string Change = "";
        public string CredentialStore = "unknown";
        public bool NeedsChanges;
        internal byte[] SourceDigest;
    }

    internal static class RouteConfig
    {
        const int MaxBytes = 8 * 1024 * 1024;
        const string Invalid = "无法解析 Codex 配置。请在 CC Switch 重新开启路由。";
        const string Changed = "Codex 配置已变化。请重新检查后再试。";
        const string CannotUndo = "路由配置已被修改。已保留当前配置，可选择仅关闭检查。";
        const string FileError = "无法访问 Codex 配置。请检查文件权限并关闭正在编辑的配置文件。";
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        static void Require(bool valid, string message)
        {
            if (!valid) throw new RouteException(message);
        }

        static string Endpoint(int port)
        {
            Require(port >= 1024 && port <= 65535, "请在 CC Switch 选择有效的本机监听端口。");
            return "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/v1";
        }

        static string BuiltIn(string endpoint, string nl)
        {
            return "openai_base_url = \"" + endpoint + "\"" + nl;
        }

        static string Custom(string endpoint, string nl)
        {
            return String.Join(nl, new [] { "", "[model_providers.custom]", "name = \"custom\"",
                "base_url = \"" + endpoint + "\"", "wire_api = \"responses\"",
                "experimental_bearer_token = \"PROXY_MANAGED\"", "requires_openai_auth = false", "" });
        }

        static bool Matches(string value, string expected)
        {
            return value == expected || value == expected + "/";
        }

        // Preserve the spelling of keys, surrounding whitespace, comments and other content.
        // Only the two exact quoted scalar spellings are eligible for replacement and undo.
        static string StyleOf(string text, Node node, string expected)
        {
            Require(node != null && node.Type == Kind.Text && node.Value == expected, Changed);
            string literal = text.Substring(node.Start, node.End - node.Start);
            if (literal == "'" + expected + "'") return "single";
            if (literal == "\"" + expected + "\"") return "double";
            throw new RouteException("当前设置使用多行或转义写法，无法无损修改。请在 CC Switch 重新开启路由。");
        }

        static string Swap(string text, Node tree, string key, string style, string from, string to)
        {
            Node entry = tree.Get(key);
            Require((style == "single" || style == "double") && StyleOf(text, entry, from) == style, CannotUndo);
            int start = entry.Start + 1;
            string edited = text.Remove(start, from.Length).Insert(start, to);
            tree.Fields[key] = new Node(Kind.Text, entry.Begin, to);
            return edited;
        }

        static string ConfigPath(string home)
        {
            Require(!String.IsNullOrWhiteSpace(home) && Path.IsPathRooted(home), FileError);
            string path = Path.Combine(Path.GetFullPath(home), "config.toml");
            Require(File.Exists(path), "请先打开 Codex 并在 CC Switch 开启路由。");
            Require((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0,
                "Codex 配置不是本机普通文件，已停止修改。");
            return path;
        }

        static byte[] Read(string file)
        {
            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                Require(input.Length <= MaxBytes, "Codex 配置文件过大，无法安全核实路由。");
                byte[] data = new byte[(int)input.Length];
                int current = 0;
                while (current < data.Length)
                {
                    int count = input.Read(data, current, data.Length - current);
                    Require(count > 0, Changed);
                    current += count;
                }
                Require(input.ReadByte() < 0, Changed);
                return data;
            }
        }

        static byte[] Digest(byte[] data)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(data);
        }

        static string Decode(byte[] data, out string bom)
        {
            string value = Utf8.GetString(data);
            bom = value.Length > 0 && value[0] == '\uFEFF' ? "\uFEFF" : "";
            return value.Substring(bom.Length);
        }

        static void Replace(string file, byte[] before, string after, bool requireNoAuthFile = false)
        {
            byte[] bytes = Utf8.GetBytes(after);
            Require(bytes.Length <= MaxBytes, "Codex 配置已超过大小限制。");
            if (bytes.SequenceEqual(before)) return;
            string staged = Path.Combine(Path.GetDirectoryName(file), ".remote-route-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool ownsTemp = false;
            try
            {
                using (var temp = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemp = true;
                    temp.Write(bytes, 0, bytes.Length);
                    temp.Flush(true);
                }
                // Deny in-place writes during the final equality check and replace.
                using (var original = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    Require(original.Length == before.Length &&
                        (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 &&
                        before.SequenceEqual(Read(file)), Changed);
                    if (requireNoAuthFile) CheckNoAuth(Path.GetDirectoryName(file));
                    File.Replace(staged, file, null);
                    ownsTemp = false;
                }
            }
            finally
            {
                if (ownsTemp) File.Delete(staged);
            }
        }

        public static RoutePlan Inspect(string home, int port)
        {
            var result = new RoutePlan();
            try
            {
                byte[] source = Read(ConfigPath(home));
                result.SourceDigest = Digest(source);
                string bom;
                string text = Decode(source, out bom);
                Evaluate(text, Endpoint(port), result);
            }
            catch (RouteException e) { result.Issue = e.Message; }
            catch (DecoderFallbackException) { result.Issue = Invalid; }
            catch (Exception) { result.Issue = FileError; }
            if (result.Issue.Length != 0)
            {
                result.NeedsChanges = false;
                result.Prefix = result.Suffix = result.ProviderEdit = "";
                result.EffectiveProvider = result.Provider;
            }
            return result;
        }

        static Node Evaluate(string text, string endpoint, RoutePlan plan)
        {
            Node root = new Parser(text).Read();
            string store = root.StringKey("cli_auth_credentials_store", "file");
            Require(store == "file" || store == "keyring" || store == "auto" || store == "ephemeral",
                    "无法识别 Codex 的登录存储设置，已保留原配置。");
            plan.CredentialStore = store;
            string provider = root.StringKey("model_provider", "openai");
            Require(provider == "openai" || provider == "custom", "请在 CC Switch 中为 Codex 启用本地路由。");
            plan.Provider = plan.EffectiveProvider = provider;
            Require(root.Get("profile") == null && !root.HasContents("profiles"),
                "检测到独立配置档案，请核实模型路由。");
            Require(Matches(root.StringKey("chatgpt_base_url", "https://chatgpt.com/backend-api"),
                "https://chatgpt.com/backend-api"), "请恢复官方 ChatGPT 服务地址后再登录。");
            Require(root.StringKey("forced_login_method", "chatgpt") == "chatgpt", "当前 Codex 策略不允许 ChatGPT 登录。");
            Node desktop = root.Section("desktop"), features = root.Section("features");
            Require(desktop == null || !desktop.BoolKey("runCodexInWindowsSubsystemForLinux", false),
                "当前使用 WSL。请切换到 Windows 本机环境。");
            Require(features == null || features.BoolKey("hooks", true), "请在 Codex 中启用钩子。");
            string review = root.StringKey("guardian_model_provider", provider);
            Require(review == "openai" || review == "custom", "审批模型指定了其他提供商，请先核对。");

            Node providers = root.Section("model_providers");
            plan.HadTable = providers != null;
            Require(providers == null || providers.Fields.Keys.All(k => k == "custom"),
                "还有其他模型提供商，暂时无法确认所有本地对话的去向。");
            Node custom = providers == null ? null : providers.Section("custom");
            string builtin = root.StringKey("openai_base_url", null);
            Require(builtin != null || custom != null, "请在 CC Switch 的 Codex 页面开始路由。");
            Require(builtin == null || Matches(builtin, endpoint), "内置模型地址与 CC Switch 不一致，请重新开启路由。");
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";
            if (custom == null)
            {
                Require(provider == "openai", "缺少当前自定义模型配置，请重新开启路由。");
                Require(providers == null || !providers.Inline, "无法补全内联提供商表，请在 CC Switch 重新开启路由。");
                plan.Suffix = Custom(endpoint, nl);
            }
            else
            {
                Require(Matches(custom.StringKey("base_url", null), endpoint) &&
                        custom.StringKey("wire_api", "responses") == "responses",
                    "旧会话没有使用同一条本地路由，请在 CC Switch 重新开启路由。");
                Require(!String.IsNullOrWhiteSpace(custom.StringKey("name", null)), Invalid);
                string token = custom.StringKey("experimental_bearer_token", null);
                bool auth = custom.BoolKey("requires_openai_auth", false);
                string[] allowed = { "name", "base_url", "wire_api", "requires_openai_auth",
                    "experimental_bearer_token", "request_max_retries", "stream_max_retries",
                    "stream_idle_timeout_ms", "supports_websockets", "capabilities" };
                Require(custom.Fields.Keys.All(k => allowed.Contains(k)) &&
                        (token == null || token == "PROXY_MANAGED"),
                    "自定义配置含独立凭据或连接参数，请由 CC Switch 接管。");
                Require(auth || token == "PROXY_MANAGED", "没有发现 CC Switch 的路由标记，请重新启用。");
                if (provider == "custom" && !auth)
                {
                    // The attached CC Switch route is already local and owns credential selection.
                    // Use the built-in provider for account features, keep custom for saved threads.
                    Require(token == "PROXY_MANAGED", "请在 CC Switch 重新启用本地路由。");
                    plan.ProviderEdit = StyleOf(text, root.Get("model_provider"), "custom");
                    plan.EffectiveProvider = "openai";
                }
                custom.BoolKey("supports_websockets", false);
                custom.Section("capabilities");
                foreach (string field in new [] { "request_max_retries", "stream_max_retries", "stream_idle_timeout_ms" })
                {
                    Node value = custom.Get(field);
                    Require(value == null || value.Type == Kind.Unsigned, Invalid);
                }
                if (builtin == null) plan.Prefix = BuiltIn(endpoint, nl);
            }
            plan.NeedsChanges = plan.Prefix.Length + plan.Suffix.Length + plan.ProviderEdit.Length > 0;
            return root;
        }

        public static void Apply(string home, int port, RoutePlan plan)
        {
            try
            {
                Require(plan != null && String.IsNullOrEmpty(plan.Issue) && plan.SourceDigest != null, Changed);
                string path = ConfigPath(home), endpoint = Endpoint(port), bom;
                byte[] before = Read(path);
                Require(Digest(before).SequenceEqual(plan.SourceDigest), Changed);
                string text = Decode(before, out bom);
                var actual = new RoutePlan();
                Node tree = Evaluate(text, endpoint, actual);
                Require(plan.Prefix == actual.Prefix && plan.Suffix == actual.Suffix &&
                        plan.HadTable == actual.HadTable && plan.Provider == actual.Provider &&
                        plan.ProviderEdit == actual.ProviderEdit && plan.EffectiveProvider == actual.EffectiveProvider &&
                        plan.CredentialStore == actual.CredentialStore &&
                        plan.NeedsChanges == actual.NeedsChanges, Changed);
                if (!actual.NeedsChanges) return;
                if (actual.ProviderEdit != "")
                    text = Swap(text, tree, "model_provider", actual.ProviderEdit, "custom", "openai");
                string merged = actual.Prefix + text + actual.Suffix;
                var verify = new RoutePlan();
                Evaluate(merged, endpoint, verify);
                Require(!verify.NeedsChanges && verify.Provider == actual.EffectiveProvider &&
                        verify.CredentialStore == actual.CredentialStore, Changed);
                Replace(path, before, bom + merged);
            }
            catch (RouteException) { throw; }
            catch (DecoderFallbackException) { throw new RouteException(Invalid); }
            catch (Exception) { throw new RouteException(FileError); }
        }

        public static void Undo(string home, int port, string prefix, string suffix, bool hadTable, string providerEdit = "")
        {
            try
            {
                bool removeBuiltin = !String.IsNullOrEmpty(prefix), removeCustom = !String.IsNullOrEmpty(suffix);
                bool revertProvider = !String.IsNullOrEmpty(providerEdit);
                if (!removeBuiltin && !removeCustom && !revertProvider) return;
                Require(!removeCustom || (!removeBuiltin && !revertProvider), CannotUndo);
                string path = ConfigPath(home), endpoint = Endpoint(port), bom;
                byte[] before = Read(path);
                string text = Decode(before, out bom);
                RoutePlan current = new RoutePlan();
                Node tree = Evaluate(text, endpoint, current);
                Require(!current.NeedsChanges, CannotUndo);
                if (revertProvider)
                {
                    Node providers = tree.Section("model_providers");
                    Node custom = providers == null ? null : providers.Section("custom");
                    Require(hadTable && custom != null &&
                        custom.StringKey("experimental_bearer_token", null) == "PROXY_MANAGED" &&
                        !custom.BoolKey("requires_openai_auth", false), CannotUndo);
                    text = Swap(text, tree, "model_provider", providerEdit, "openai", "custom");
                }
                if (removeBuiltin || removeCustom)
                {
                    string block = removeBuiltin ? prefix : suffix;
                    string nl = block.Contains("\r\n") ? "\r\n" : "\n";
                    Require(block == (removeBuiltin ? BuiltIn(endpoint, nl) : Custom(endpoint, nl)), CannotUndo);
                    int start = text.IndexOf(block, StringComparison.Ordinal);
                    Require(start >= 0 && text.LastIndexOf(block, StringComparison.Ordinal) == start, CannotUndo);
                    if (removeBuiltin)
                    {
                        Node field = tree.Get("openai_base_url");
                        Require(field != null && field.Begin == start && hadTable, CannotUndo);
                        tree.Fields.Remove("openai_base_url");
                    }
                    else
                    {
                        Node providers = tree.Section("model_providers");
                        Node field = providers == null ? null : providers.Section("custom");
                        Require(field != null && field.Begin == start + nl.Length, CannotUndo);
                        providers.Fields.Remove("custom");
                        if (!hadTable && providers.Fields.Count == 0) tree.Fields.Remove("model_providers");
                    }
                    text = text.Remove(start, block.Length);
                }
                var restored = new RoutePlan();
                Node checkedTree = Evaluate(text, endpoint, restored);
                Require(tree.Same(checkedTree) && restored.Prefix == (prefix ?? "") &&
                        restored.Suffix == (suffix ?? "") && restored.ProviderEdit == (providerEdit ?? "") &&
                        restored.HadTable == hadTable, CannotUndo);
                Replace(path, before, bom + text);
            }
            catch (RouteException) { throw; }
            catch (DecoderFallbackException) { throw new RouteException(Invalid); }
            catch (Exception) { throw new RouteException(FileError); }
        }

        // This only prepares a signed-out user's storage preference after explicit consent.
        // The caller separately verifies account status and that the target vault is unused.
        // Never read or modify an authentication file, login session or vault item here.
        static void CheckNoAuth(string home)
        {
            try { File.GetAttributes(Path.Combine(home, "auth.json")); }
            catch (FileNotFoundException) { return; }
            throw new RouteException("检测到已有登录文件，已保留原登录设置。");
        }

        const string StoreField = "cli_auth_credentials_store";
        static string StoreAddition(string change)
        {
            Require(change == "add-lf" || change == "add-crlf", CannotUndo);
            return StoreField + " = \"keyring\"" + (change == "add-crlf" ? "\r\n" : "\n");
        }

        static Node EvaluateLogin(string text, string endpoint, LoginPlan login)
        {
            var route = new RoutePlan();
            Node tree = Evaluate(text, endpoint, route);
            Require(!route.NeedsChanges, "请先补全 Codex 的两条本地模型入口。");
            login.CredentialStore = route.CredentialStore;
            Require(route.CredentialStore != "auto", "当前由 Codex 自动选择登录存储，已保留该设置。");
            Require(route.CredentialStore != "ephemeral", "当前登录仅在内存中有效，已保留该设置。");
            if (route.CredentialStore == "file")
            {
                Node entry = tree.Get(StoreField);
                login.Change = entry == null ? (text.Contains("\r\n") ? "add-crlf" : "add-lf") :
                    StyleOf(text, entry, "file");
                login.NeedsChanges = true;
            }
            return tree;
        }

        public static LoginPlan InspectLogin(string home, int port)
        {
            var plan = new LoginPlan();
            try
            {
                string path = ConfigPath(home), bom;
                CheckNoAuth(home);
                byte[] source = Read(path);
                plan.SourceDigest = Digest(source);
                EvaluateLogin(Decode(source, out bom), Endpoint(port), plan);
            }
            catch (RouteException e) { plan.Issue = e.Message; }
            catch (DecoderFallbackException) { plan.Issue = Invalid; }
            catch (Exception) { plan.Issue = FileError; }
            if (plan.Issue.Length > 0)
            {
                plan.NeedsChanges = false;
                plan.Change = "";
            }
            return plan;
        }

        public static void ApplyLogin(string home, int port, LoginPlan plan)
        {
            try
            {
                Require(plan != null && String.IsNullOrEmpty(plan.Issue) && plan.SourceDigest != null, Changed);
                string path = ConfigPath(home), endpoint = Endpoint(port), bom;
                CheckNoAuth(home);
                byte[] before = Read(path);
                Require(plan.SourceDigest.SequenceEqual(Digest(before)), Changed);
                string text = Decode(before, out bom);
                var current = new LoginPlan();
                Node tree = EvaluateLogin(text, endpoint, current);
                Require(plan.CredentialStore == current.CredentialStore && plan.Change == current.Change &&
                        plan.NeedsChanges == current.NeedsChanges, Changed);
                if (!current.NeedsChanges) return;
                if (tree.Get(StoreField) == null)
                {
                    text = StoreAddition(current.Change) + text;
                    tree.Fields.Add(StoreField, new Node(Kind.Text, 0, "keyring"));
                }
                else text = Swap(text, tree, StoreField, current.Change, "file", "keyring");
                var verify = new LoginPlan();
                Require(tree.Same(EvaluateLogin(text, endpoint, verify)) && !verify.NeedsChanges &&
                        verify.CredentialStore == "keyring", Changed);
                Replace(path, before, bom + text, true);
            }
            catch (RouteException) { throw; }
            catch (DecoderFallbackException) { throw new RouteException(Invalid); }
            catch (Exception) { throw new RouteException(FileError); }
        }

        // Roll back only when the official sign-in was cancelled or failed AND no login exists.
        public static void UndoLogin(string home, int port, string change)
        {
            if (String.IsNullOrEmpty(change)) return;
            try
            {
                string path = ConfigPath(home), endpoint = Endpoint(port), bom;
                CheckNoAuth(home);
                byte[] before = Read(path);
                string text = Decode(before, out bom);
                var current = new LoginPlan();
                Node tree = EvaluateLogin(text, endpoint, current);
                Node entry = tree.Get(StoreField);
                Require(!current.NeedsChanges && current.CredentialStore == "keyring" && entry != null, CannotUndo);
                if (change == "single" || change == "double")
                    text = Swap(text, tree, StoreField, change, "keyring", "file");
                else
                {
                    string block = StoreAddition(change);
                    int start = text.IndexOf(block, StringComparison.Ordinal);
                    Require(start == entry.Begin && text.LastIndexOf(block, StringComparison.Ordinal) == start, CannotUndo);
                    text = text.Remove(start, block.Length);
                    tree.Fields.Remove(StoreField);
                }
                var restored = new LoginPlan();
                Require(tree.Same(EvaluateLogin(text, endpoint, restored)) && restored.Change == change, CannotUndo);
                Replace(path, before, bom + text, true);
            }
            catch (RouteException) { throw; }
            catch (DecoderFallbackException) { throw new RouteException(Invalid); }
            catch (Exception) { throw new RouteException(FileError); }
        }

        // A syntax reader for the TOML forms Codex writes. Unknown structures fail closed.
        // Scope, comments and quoting are resolved before inspecting any setting.
        enum Kind { Table, TableArray, Array, Text, Boolean, Unsigned, Literal }

        sealed class Node
        {
            public readonly Kind Type;
            public readonly int Begin;
            public int Start, End;
            public readonly string Value;
            public readonly Dictionary<string, Node> Fields;
            public readonly List<Node> Items;
            public bool Inline, Declared, Dotted;

            public Node(Kind type, int begin, string value = null)
            {
                Type = type;
                Begin = begin;
                Value = value;
                if (type == Kind.Table) Fields = new Dictionary<string, Node>(StringComparer.Ordinal);
                if (type == Kind.TableArray || type == Kind.Array) Items = new List<Node>();
            }

            public Node Get(string key)
            {
                Node value;
                return Fields.TryGetValue(key, out value) ? value : null;
            }

            public bool HasContents(string key)
            {
                Node value = Section(key);
                return value != null && value.Fields.Count != 0;
            }

            public Node Section(string key)
            {
                Node value = Get(key);
                Require(value == null || value.Type == Kind.Table, Invalid);
                return value;
            }

            public string StringKey(string key, string fallback)
            {
                Node value = Get(key);
                if (value == null) return fallback;
                Require(value.Type == Kind.Text, Invalid);
                return value.Value;
            }

            public bool BoolKey(string key, bool fallback)
            {
                Node value = Get(key);
                if (value == null) return fallback;
                Require(value.Type == Kind.Boolean, Invalid);
                return value.Value == "true";
            }

            public bool Same(Node other)
            {
                if (other == null || Type != other.Type || Value != other.Value) return false;
                if (Fields != null)
                {
                    if (Fields.Count != other.Fields.Count) return false;
                    foreach (var pair in Fields)
                        if (!pair.Value.Same(other.Get(pair.Key))) return false;
                }
                if (Items != null)
                {
                    if (Items.Count != other.Items.Count) return false;
                    for (int i = 0; i < Items.Count; i++)
                        if (!Items[i].Same(other.Items[i])) return false;
                }
                return true;
            }
        }

        sealed class Parser
        {
            readonly string text;
            int index, entries;
            const int MaxDepth = 100;
            const int MaxItems = 100000;
            static readonly Regex Integer = new Regex(@"\A[+-]?(?:0|[1-9](?:_?[0-9])*)\z", RegexOptions.CultureInvariant);
            static readonly Regex BaseInteger = new Regex(
                @"\A0(?:x[0-9A-Fa-f](?:_?[0-9A-Fa-f])*|o[0-7](?:_?[0-7])*|b[01](?:_?[01])*)\z", RegexOptions.CultureInvariant);
            static readonly Regex Floating = new Regex(
                @"\A[+-]?(?:nan|inf|(?:0|[1-9](?:_?[0-9])*)(?:\.[0-9](?:_?[0-9])*(?:[eE][+-]?[0-9](?:_?[0-9])*)?|[eE][+-]?[0-9](?:_?[0-9])*))\z",
                RegexOptions.CultureInvariant);
            static readonly Regex Timestamp = new Regex(
                @"\A(?:(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})(?:[tT ](?<time>[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\.[0-9]+)?(?:[zZ]|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])?)?|(?<time>[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\.[0-9]+)?)\z",
                RegexOptions.CultureInvariant);

            public Parser(string input) { text = input; }
            bool End { get { return index >= text.Length; } }
            char Next { get { return End ? '\0' : text[index]; } }
            bool Accept(char c)
            {
                if (Next != c) return false;
                index++;
                return true;
            }

            void Expect(char c) { Require(Accept(c), Invalid); }
            void Spaces() { while (Next == ' ' || Next == '\t') index++; }
            bool NewLine()
            {
                if (Accept('\r')) { Expect('\n'); return true; }
                return Accept('\n');
            }

            static void Printable(char c)
            {
                Require((c >= ' ' && c != '\u007f') || c == '\t', Invalid);
            }

            void Comment()
            {
                if (!Accept('#')) return;
                while (!End && Next != '\r' && Next != '\n') Printable(text[index++]);
            }

            void Trivia()
            {
                do { Spaces(); Comment(); } while (NewLine());
            }

            public Node Read()
            {
                var root = new Node(Kind.Table, 0);
                Node current = root;
                Trivia();
                while (!End)
                {
                    Require(++entries <= MaxItems, Invalid);
                    int begin = index;
                    if (Accept('['))
                    {
                        bool array = Accept('[');
                        List<string> keys = Keys();
                        Expect(']');
                        if (array) Expect(']');
                        current = Declare(root, keys, array, begin);
                    }
                    else
                    {
                        Assignment(current, 0);
                    }
                    Spaces();
                    Comment();
                    Require(End || NewLine(), Invalid);
                    Trivia();
                }
                return root;
            }

            static Node Declare(Node table, List<string> keys, bool array, int begin)
            {
                for (int n = 0; n < keys.Count; n++)
                {
                    bool final = n == keys.Count - 1;
                    Node child = table.Get(keys[n]);
                    if (child == null)
                    {
                        child = new Node(final && array ? Kind.TableArray : Kind.Table, begin);
                        table.Fields.Add(keys[n], child);
                    }
                    if (child.Type == Kind.TableArray)
                    {
                        if (final)
                        {
                            Require(array, Invalid);
                            child.Items.Add(new Node(Kind.Table, begin) { Declared = true });
                        }
                        table = child.Items[child.Items.Count - 1];
                        continue;
                    }
                    Require(!child.Inline && child.Type == Kind.Table, Invalid);
                    if (final)
                    {
                        Require(!array && !child.Declared && !child.Dotted, Invalid);
                        child.Declared = true;
                    }
                    table = child;
                }
                return table;
            }

            void Assignment(Node table, int depth)
            {
                int begin = index;
                List<string> keys = Keys();
                Require(depth + keys.Count <= MaxDepth, Invalid);
                Expect('=');
                Spaces();
                for (int n = 0; n < keys.Count - 1; n++)
                {
                    Node child = table.Get(keys[n]);
                    if (child == null)
                    {
                        child = new Node(Kind.Table, begin);
                        table.Fields.Add(keys[n], child);
                    }
                    Require(child.Type == Kind.Table && !child.Inline && !child.Declared, Invalid);
                    child.Dotted = true;
                    table = child;
                }
                string name = keys[keys.Count - 1];
                Require(table.Get(name) == null, Invalid);
                int start = index;
                Node value = Value(begin, depth + keys.Count);
                value.Start = start;
                value.End = index;
                table.Fields.Add(name, value);
            }

            static bool Bare(char c)
            {
                return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') ||
                    (c >= 'A' && c <= 'Z') || c == '-' || c == '_';
            }

            List<string> Keys()
            {
                var keys = new List<string>();
                do
                {
                    Spaces();
                    if (Next == '"' || Next == '\'')
                        keys.Add(Quoted(false));
                    else
                    {
                        int begin = index;
                        while (Bare(Next)) index++;
                        Require(index > begin, Invalid);
                        keys.Add(text.Substring(begin, index - begin));
                    }
                    Require(keys.Count <= MaxDepth, Invalid);
                    Spaces();
                } while (Accept('.'));
                return keys;
            }

            Node Value(int begin, int depth)
            {
                Require(++entries <= MaxItems && depth <= MaxDepth && !End, Invalid);
                if (Next == '"' || Next == '\'') return new Node(Kind.Text, begin, Quoted(true));
                if (Accept('['))
                {
                    Node result = new Node(Kind.Array, begin);
                    Trivia();
                    while (!Accept(']'))
                    {
                        result.Items.Add(Value(index, depth + 1));
                        Trivia();
                        if (Accept(']')) break;
                        Expect(',');
                        Trivia();
                    }
                    return result;
                }
                if (Accept('{'))
                {
                    var result = new Node(Kind.Table, begin);
                    Spaces();
                    if (!Accept('}'))
                    {
                        do
                        {
                            Spaces();
                            Assignment(result, depth);
                            Spaces();
                        } while (Accept(','));
                        Expect('}');
                    }
                    result.Inline = true;
                    return result;
                }
                int offset = index;
                while (!End && Next != ',' && Next != ']' && Next != '}' &&
                       Next != '#' && Next != '\r' && Next != '\n')
                {
                    Require(index - offset < 1024, Invalid);
                    Printable(text[index++]);
                }
                string scalar = text.Substring(offset, index - offset).TrimEnd(' ', '\t');
                if (scalar == "true" || scalar == "false") return new Node(Kind.Boolean, begin, scalar);
                if (Integer.IsMatch(scalar))
                {
                    long value;
                    Require(Int64.TryParse(scalar.Replace("_", ""), NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out value), Invalid);
                    return new Node(value >= 0 ? Kind.Unsigned : Kind.Literal, begin, scalar);
                }
                if (BaseInteger.IsMatch(scalar))
                {
                    string digits = scalar.Substring(2).Replace("_", "");
                    int radix = scalar[1] == 'x' ? 16 : scalar[1] == 'o' ? 8 : 2;
                    try { Require(Convert.ToUInt64(digits, radix) <= Int64.MaxValue, Invalid); }
                    catch (OverflowException) { throw new RouteException(Invalid); }
                    return new Node(Kind.Unsigned, begin, scalar);
                }
                Require(Floating.IsMatch(scalar) || ValidTimestamp(scalar), Invalid);
                return new Node(Kind.Literal, begin, scalar);
            }

            static bool ValidTimestamp(string scalar)
            {
                Match m = Timestamp.Match(scalar);
                if (!m.Success) return false;
                DateTime temp;
                return (!m.Groups["date"].Success || DateTime.TryParseExact(m.Groups["date"].Value,
                        "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out temp)) &&
                       (!m.Groups["time"].Success || DateTime.TryParseExact(m.Groups["time"].Value,
                        "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out temp));
            }

            string Quoted(bool allowMultiline)
            {
                char quote = text[index++];
                bool multiline = allowMultiline && index + 1 < text.Length &&
                    text[index] == quote && text[index + 1] == quote;
                if (multiline) { index += 2; NewLine(); }
                var value = new StringBuilder();
                while (!End)
                {
                    if (Accept(quote))
                    {
                        if (!multiline) return value.ToString();
                        int count = 1;
                        while (Accept(quote)) count++;
                        Require(count <= 5, Invalid);
                        if (count >= 3) return value.Append(quote, count - 3).ToString();
                        value.Append(quote, count);
                    }
                    else if (quote == '"' && Accept('\\'))
                    {
                        if (multiline && (Next == ' ' || Next == '\t' || Next == '\n' || Next == '\r'))
                        {
                            Spaces();
                            Require(NewLine(), Invalid);
                            do { Spaces(); } while (NewLine());
                        }
                        else Escape(value);
                    }
                    else if (multiline && NewLine()) value.Append('\n');
                    else
                    {
                        Printable(Next);
                        value.Append(text[index++]);
                    }
                }
                throw new RouteException(Invalid);
            }

            void Escape(StringBuilder value)
            {
                Require(!End, Invalid);
                char c = text[index++];
                switch (c)
                {
                    case 'b': value.Append('\b'); return;
                    case 't': value.Append('\t'); return;
                    case 'n': value.Append('\n'); return;
                    case 'f': value.Append('\f'); return;
                    case 'r': value.Append('\r'); return;
                    case '"': case '\\': value.Append(c); return;
                    case 'u': case 'U':
                        int count = c == 'U' ? 8 : 4;
                        uint scalar;
                        Require(index + count <= text.Length, Invalid);
                        Require(UInt32.TryParse(text.Substring(index, count), NumberStyles.AllowHexSpecifier,
                            CultureInfo.InvariantCulture, out scalar) && scalar <= 0x10ffff &&
                            (scalar < 0xd800 || scalar > 0xdfff), Invalid);
                        index += count;
                        value.Append(Char.ConvertFromUtf32((int)scalar));
                        return;
                    default: throw new RouteException(Invalid);
                }
            }
        }
    }
}
