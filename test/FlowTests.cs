using System;
using System.IO;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using System.Text;
using System.Linq;
using System.Web.Script.Serialization;

namespace RemoteRoute
{
    internal static class FlowTests
    {
        const int Port=15721;
        const string Mock = "model_provider = 'custom'\r\nmodel = \"gpt-6.3-astra\"\r\n"+
            "check_for_update_on_startup=false\r\nweb_search=\"disabled\"\r\n"+
            "[model_providers.custom]\r\nname='OpenAI'\r\nbase_url='http://127.0.0.1:15721/v1'\r\n"+
            "wire_api='responses'\r\nexperimental_bearer_token='PROXY_MANAGED'\r\nrequires_openai_auth=false\r\n"+
            "[analytics]\r\nenabled=false\r\n[feedback]\r\nenabled=false\r\n[skills.bundled]\r\nenabled=false\r\n";
        static void Assert(bool ok,string name) {if(!ok)throw new Exception(name);}
        static void Fails(Action test)
        {
            try {test();}
            catch(SafeError){return;}
            catch(RouteException){return;}
            throw new Exception("Refusal expected");
        }
        internal static void Run()
        {
            string folder=Path.Combine(Path.GetTempPath(),"RRFlow-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var original = new Dictionary<string,string>();
            Action<string,string> set=delegate(string k,string v){
                if(!original.ContainsKey(k))original[k]=Environment.GetEnvironmentVariable(k);
                Environment.SetEnvironmentVariable(k,v,EnvironmentVariableTarget.Process);
            };
            try
            {
                var p = new Paths(Path.Combine(folder,"路由 测试"),Path.Combine(folder,"switch"));
                Directory.CreateDirectory(p.Home);
                foreach(string var in new[]{"USERPROFILE","HOME","APPDATA","LOCALAPPDATA","XDG_CONFIG_HOME","XDG_CACHE_HOME","TEMP","TMP"})
                    set(var, Directory.CreateDirectory(Path.Combine(folder,var)).FullName);
                set("CODEX_HOME",p.Home);set("CODEX_SQLITE_HOME",p.Home);
                foreach(string var in new[]{"OPENAI_API_KEY","OPENAI_BASE_URL","OPENAI_API_BASE","CODEX_ACCESS_TOKEN","CODEX_API_KEY","CODEX_CONFIG_PROFILE","CODEX_CHATGPT_BASE_URL","CODEX_THREAD_ID","CODEX_SESSION_ID","CODEX_APP_TOOLS_PIPE_PATH"})set(var,null);
                foreach(string var in new[]{"HTTP_PROXY","HTTPS_PROXY","ALL_PROXY","WS_PROXY","WSS_PROXY"}) set(var,"http://127.0.0.1:1");
                set("NO_PROXY","127.0.0.1,localhost,::1");
                string file=Path.Combine(p.Home,"config.toml");
                File.WriteAllText(file,Mock,Data.Utf8);
                var cc=new CcState {Installed=true,Ready=true,Attached=true,Healthy=true,ThirdParty=true,TargetTag=CCSwitch.Tag("slot1"),Port=Port,Logging=true};
                var store=new RouteStore(p,()=>cc);
                var plan=RouteConfig.Inspect(p.Home,Port);
                Assert(Flow.Choose(cc,plan,null,"out",false,false).Kind==Step.Login,"route first");
                Assert(Flow.Choose(cc,plan,null,"out",true,false).Kind==Step.Account,"preserve account file");
                Assert(Flow.Choose(cc,plan,null,"chatgpt",true,false).Kind==Step.Setup,"retain login");
                Assert(Flow.Choose(cc,plan,null,"other",true,false).Kind==Step.Account,"non ChatGPT identity");
                Assert(Flow.Choose(new CcState{Installed=true},null,null,null,false,false).Kind==Step.Switch,"service-first");
                Assert(store.Activate(),"first activate");
                Assert(!store.Activate(),"idempotent");
                var r=store.Current();
                Assert(r.Provider=="openai" && r.Store=="file" && r.ProviderEdit=="single","record actual provider and field");
                var current=RouteConfig.Inspect(p.Home,Port);
                Assert(!current.NeedsChanges && String.IsNullOrEmpty(current.Issue),"both entrances routed");
                Fails(()=>store.PrepareWindowsLogin(()=>"unknown",()=>"out"));
                Fails(()=>store.PrepareWindowsLogin(()=>"other",()=>"out"));
                Fails(()=>store.PrepareWindowsLogin(()=>"out",()=>"chatgpt"));
                store.PrepareWindowsLogin(()=>"out",()=>"out");
                Assert(RouteConfig.Inspect(p.Home,Port).CredentialStore=="keyring" && store.Current().Store=="keyring","login storage preference");
                store.CheckForLogin();
                store.RestoreUnsignedPreference(()=>"chatgpt");
                Assert(store.Current().Store=="keyring","do not switch active vault");
                store.CheckSubmission("TEST_PRIVATE_SESSION");
                string receipt=File.ReadAllText(p.Receipt);
                Assert(!receipt.Contains("TEST_PRIVATE_SESSION") && receipt.Contains(CCSwitch.Tag(r.Generation+"codex_TEST_PRIVATE_SESSION")),"correlate only digest");
                cc.Ready=false;Fails(()=>store.CheckSubmission("off"));cc.Ready=true;
                cc.TargetTag=CCSwitch.Tag("slot2");Fails(()=>store.CheckForLogin());
                Assert(Flow.Choose(cc,RouteConfig.Inspect(p.Home,Port),store.Current(),"chatgpt",false,true).Kind==Step.Change,"target changed");
                Assert(Flow.Choose(cc,RouteConfig.Inspect(p.Home,Port),store.Current(),"out",false,true).Index==1,"changed route and signed out");
                var priorChange=store.Current().LoginChange;
                store.Activate(true);
                var replaced=store.Current();
                Assert(replaced.Target==cc.TargetTag && replaced.ProviderEdit=="single" && !String.IsNullOrEmpty(priorChange) && replaced.LoginChange==priorChange && r.Generation!=replaced.Generation, "replace retains rollback proof");
                store.RestoreUnsignedPreference(()=>"out");
                Assert(store.Current().Store=="file","cancel rollback keyring");
                store.Stop(true);
                Assert(File.ReadAllText(file)==Mock,"undo exact");
                Assert(!File.Exists(p.State) && !File.Exists(p.Receipt),"removed state");
                TestRealPackage(p,file);
                var core=new CoreStatus{Account="chatgpt",Entered=true,Local=true,Provider=r.Provider,Trusted=2,Registered=2};
                Assert(Flow.Connected(core,r,true,null).Kind==Step.Restart,"stale desktop");
                Assert(Flow.Connected(core,r,false,null).Kind==Step.Pair,"ready to pair");
                Assert(Flow.Connected(core,r,false,new Stamp{Generation="old"}).Kind==Step.Pair,"stale confirmation");
                Assert(Flow.Connected(core,r,false,new Stamp{Generation=r.Generation,Time=Data.Now}).Kind==Step.Done,"verified receipt");
                core.Entered=false;Assert(Flow.Connected(core,r,false,null).Kind==Step.Account,"not app-visible");
                core.Entered=true;core.Local=false;Assert(Flow.Connected(core,r,false,null).Kind==Step.Retry,"bad address");
                core.Local=true;core.Trusted=0;Assert(Flow.Connected(core,r,false,null).Kind==Step.Trust,"trust required");
                Assert(Panel.EvidencePage(new Evidence{Accepted=1,Matched=false}).Kind!=Step.Done,"no false attribution");
            }
            finally
            {
                foreach(var pair in original)Environment.SetEnvironmentVariable(pair.Key,pair.Value,EnvironmentVariableTarget.Process);
                var check=Path.GetFullPath(folder);
                if(check.StartsWith(Path.GetTempPath().TrimEnd('\\')+@"\RRFlow-",StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(check) && (File.GetAttributes(check)&FileAttributes.ReparsePoint)==0)Directory.Delete(check,true);
            }
        }
        static void TestRealPackage(Paths paths,string file)
        {
            Package.Stage(paths);
            var cli = new Codex(paths.Home,paths.Market);
            cli.Install();
            Assert(cli.Installed() && Package.Intact(paths),"embedded install");
            var cc=new CcState {Installed=true,Ready=true,Attached=true,Healthy=true,ThirdParty=true,TargetTag=CCSwitch.Tag("slot1"),Port=Port,Logging=true};
            var saved=new RouteStore(paths,()=>cc);
            saved.Activate();
            saved.PrepareWindowsLogin(cli.KeyringState, cli.LoginState);
            Assert(!File.Exists(Path.Combine(paths.Home,"auth.json")),"no file before account");
            var core=cli.InspectCore(Port);
            Console.WriteLine("Installed hook definitions: "+core.Registered+". Trusted before user review: "+core.Trusted);
            Assert(core.Registered==2, "both hooks must be discovered on Windows");
            Assert(core.Local && core.Provider=="openai" && core.Trusted==0 && !core.Entered && core.Account=="out","effective settings, plugin registered without trust");
            var guard=Path.Combine(paths.Market,Package.PluginFolder,@"hooks\Guard.exe");
            foreach(string mode in new []{"--submit","--compact"})
            {
                bool compact=mode=="--compact";
                var info=new ProcessStartInfo(guard,mode){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                    RedirectStandardError=true,RedirectStandardOutput=true,WorkingDirectory=paths.Home};
                using(var proc=Process.Start(info))
                {
                    proc.StandardInput.WriteLine("{\"session_id\":\"privacy_TEST\",\"hook_event_name\":\""+(compact?"PreCompact":"UserPromptSubmit")+"\",\"prompt\":\"private_TEST\"}");
                    proc.StandardInput.Close();
                    var data=proc.StandardOutput.ReadToEnd();
                    Assert(proc.WaitForExit(9000) && proc.ExitCode==0,"guard exit");
                    Assert(!data.Contains("privacy_TEST") && !data.Contains("private_TEST") && data.Contains(compact?"\"continue\":false":"\"decision\":\"block\""),"wrong route guard");
                }
            }
            saved.RestoreUnsignedPreference(cli.LoginState);
            saved.Stop(true);
            cli.Remove();Package.Clean(paths);
            Assert(!cli.Installed() && !File.Exists(paths.State) && !Directory.Exists(paths.Market),"remove after integration");
            Assert(!File.Exists(Path.Combine(paths.Home,"auth.json")),"user state untouched");
            Console.WriteLine("PASS - end-to-end isolated installation + configuration, keyring preference, plugin detection, direct hook refusal, undo + remove.");
        }
    }
}
