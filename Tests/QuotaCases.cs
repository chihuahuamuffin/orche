using System.Text.Json;
using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class QuotaCases
{
    internal const string Gemini="""
        {"command":{"data":{"groups":[
        {"name":"Gemini Models","buckets":[{"window":"weekly","remaining_fraction":0.94,"reset_time":"2026-12-09T05:15:24Z"},{"window":"5h","remaining_fraction":0.93,"reset_time":"2026-12-03T06:49:33Z"}]},
        {"name":"Claude and GPT models","buckets":[{"window":"5h","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"}]}]}}}
        """;
    internal const string Codex="""
        {"rateLimits":{"primary":{"usedPercent":3,"windowDurationMins":300}},
        "rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":84,"windowDurationMins":10080,"resetsAt":1796785200},"secondary":null}}}
        """;
    internal static async Task Provider(string[] args,string directory)
    {
        bool legacy=File.Exists(Path.Combine(directory,"legacy-agy"));
        if(args[0]=="--help")
        {
            Console.Error.WriteLine(legacy?"Available commands: acp":"Available commands:\n  usage           Show account quota usage");
            return;
        }
        string name=args[0]=="app-server"?"codex":"gemini";
        File.AppendAllText(Path.Combine(directory,name+".calls"),"1\n");
        if(name=="gemini")
        {
            string[] expected=legacy?["--print","/usage","--output-format","json"]:["usage","--json"];
            if(!args.SequenceEqual(expected))throw new Exception("unexpected Antigravity request");
            Console.WriteLine(File.Exists(Path.Combine(directory,"fail-gemini"))?"{}":Gemini);return;
        }
        while(Console.ReadLine() is string line)
        {
            var msg=JsonNode.Parse(line)!;
            string method=(string)msg["method"]!;
            if(method=="initialized")continue;
            object result=method switch
            {
                "initialize"=>new {},
                "account/rateLimits/read"=>JsonNode.Parse(Codex)!,
                _=>throw new Exception("unexpected Codex request")
            };
            Console.WriteLine(JsonSerializer.Serialize(new {id=(int)msg["id"]!,result}));
            await Console.Out.FlushAsync();
        }
    }
    internal static async Task Verify(string root)
    {
        string dir=Directory.CreateDirectory(Path.Combine(root,"quota-fixture")).FullName;
        string[] keys=["ORCHE_QUOTA_FIXTURE","NEON_WORKBENCH_AGY","NEON_WORKBENCH_CODEX"];
        var previous=keys.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            Environment.SetEnvironmentVariable(keys[0],dir);
            foreach(var key in keys.Skip(1))Environment.SetEnvironmentVariable(key,Environment.ProcessPath);
            var gemini=await AccountQuota.Read(QuotaProvider.Antigravity,dir,default);
            File.WriteAllText(Path.Combine(dir,"legacy-agy"),"");
            var olderGemini=await AccountQuota.Read(QuotaProvider.Antigravity,dir,default);
            if(olderGemini.Groups.Length!=gemini.Groups.Length)throw new Exception("Legacy quota command lost model groups");
            var codex=await AccountQuota.Read(QuotaProvider.Codex,dir,default);
            using var store=new ConversationStore(dir);
            if(store.LoadQuota(QuotaProvider.Antigravity)!=null)throw new Exception("Unexpected quota before refresh");
            store.SaveQuota(QuotaProvider.Antigravity,gemini);store.SaveQuota(QuotaProvider.Codex,codex);
            var cached=store.LoadQuota(QuotaProvider.Antigravity)!;
            var windows=cached.ForModel(QuotaProvider.Antigravity,"gemini-4-neon")!.Windows;
            var weekly=windows.Single(w=>w.Period=="weekly");
            if(weekly.RemainingPercent!=94 || weekly.ResetsAt?.Hour!=5 || windows.Length!=2 ||
                cached.ForModel(QuotaProvider.Antigravity,"claude-opus")!.Windows.Single().ResetsAt!=null ||
                cached.ForModel(QuotaProvider.Antigravity,"unknown")!=null ||
                store.LoadQuota(QuotaProvider.Codex)!.Groups.Single().Windows.Single() is not {Period:"weekly",RemainingPercent:16})
                throw new Exception("Wrong provider, time window, fraction or reset time");
            File.WriteAllText(Path.Combine(dir,"fail-gemini"),"");
            try { await AccountQuota.Read(QuotaProvider.Antigravity,dir,default);throw new Exception("Expected unavailable quota"); }
            catch(InvalidDataException){}
            var zero=AccountQuota.ParseCodex(JsonNode.Parse("""{"rateLimits":{"secondary":{"usedPercent":100,"windowDurationMins":300}}}"""));
            if(zero.Groups.Single().Windows.Single() is not {Period:"5h",RemainingPercent:0,ResetsAt:null})
                throw new Exception("Exhausted quota lost");
            var extra=AccountQuota.ParseCodex(JsonNode.Parse("""
                {"rateLimits":{"primary":{"usedPercent":84}},"rateLimitsByLimitId":{
                "example-model":{"normalModelSlug":"other-model","individualLimit":{"remainingPercent":70,"resetsAt":1796785200}}}}
                """));
            if(extra.ForModel(QuotaProvider.Codex,"example-model")?.Windows.Single() is not {Period:"individual",RemainingPercent:70} ||
                extra.ForModel(QuotaProvider.Codex,"other-model")?.Windows.Single().RemainingPercent!=16)
                throw new Exception("Model-specific spend cap was confused with default account quota");
            Console.WriteLine("PASS quota commands, account windows, model groups, missing values and cached snapshots");
        }
        finally { for(int i=0;i<keys.Length;i++)Environment.SetEnvironmentVariable(keys[i],previous[i]); }
    }
}
