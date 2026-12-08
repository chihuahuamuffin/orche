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
            Console.WriteLine(File.Exists(Path.Combine(directory,"fail-gemini"))?"{}":
                File.Exists(Path.Combine(directory,"empty-weekly"))?Gemini.Replace("0.94","0").Replace("2026-12-09T05:15:24Z","2099-12-09T05:15:24Z"):Gemini);return;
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
    private static void VerifyToolTip()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 15, 0, TimeSpan.Zero);
        (TimeSpan Remaining, string Suffix)[] cases =
        [
            (new TimeSpan(3, 2, 59, 59), " (3일 2시간 후)"),
            (TimeSpan.FromDays(3), " (3일 후)"),
            (new TimeSpan(23, 59, 59), " (23시간 59분 후)"),
            (new TimeSpan(5, 30, 59), " (5시간 30분 후)"),
            (TimeSpan.FromHours(5), " (5시간 후)"),
            (TimeSpan.FromMinutes(42), " (42분 후)"),
            (TimeSpan.FromMinutes(1), " (1분 후)"),
            (TimeSpan.FromSeconds(59), " (1분 미만)"),
            (TimeSpan.Zero, ""), (TimeSpan.FromSeconds(-1), "")
        ];
        foreach (var (remaining, suffix) in cases)
        {
            var reset = now + remaining;
            var group = new QuotaGroup("Gemini", [new("weekly", 67, reset), new("5h", 60, reset)]);
            var detail = new QuotaDetail("Gemini", group, now, null, false);
            string date = $"{reset.ToLocalTime():MM.dd HH:mm}";
            string expected = $"Gemini 잔여량\n5시간 60% · {date} 초기화\n주간 67% · {date} 초기화{suffix}\n마지막 조회 {now.ToLocalTime():MM.dd HH:mm}";
            var row = new QuotaRowDetail(detail, now);
            string accessibleName = row.Detail;
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(row.Detail)) accessibleName = row.Detail;
            };
            string actual = row.Detail;
            if (actual != expected) throw new Exception($"Expected [{expected}], got [{actual}]");
            string body = row.RefreshDetail(reset);
            if (body != accessibleName || body != row.Detail ||
                remaining > TimeSpan.Zero && body != expected.Replace(suffix, ""))
                throw new Exception("Reopening the same quota detail kept an expired countdown");
        }
        Console.WriteLine("PASS weekly quota tooltip, countdown boundaries and reopen time");
    }

    internal static async Task Verify(string root)
    {
        VerifyToolTip();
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

            var geminiGroup = cached.ForModel(QuotaProvider.Antigravity, "gemini-4-neon");
            if (!QuotaFormatting.DisplayLines(geminiGroup).SequenceEqual(["5시간 93%", "주간 94%"]) ||
                QuotaFormatting.MinRemainingPercent(geminiGroup) != 93)
                throw new Exception("Wrong Gemini window order or gauge value");

            var both = AccountQuota.ParseCodex(JsonNode.Parse("""
                {"rateLimitsByLimitId":{"codex":{"primary":{"windowDurationMins":10080,"usedPercent":84},
                "secondary":{"windowDurationMins":300,"usedPercent":7}}}}
                """)).Groups.Single();
            if (both.Name != "codex" || !QuotaFormatting.DisplayLines(both).SequenceEqual(["5시간 93%", "주간 16%"]) ||
                QuotaFormatting.MinRemainingPercent(both) != 16)
                throw new Exception("Wrong Codex windows or gauge value for a shared limit group");
            if (!QuotaFormatting.DisplayLines(codex.Groups.Single()).SequenceEqual(["주간 16%"]))
                throw new Exception("Weekly-only Codex group should have exactly one line");

            var cap = extra.ForModel(QuotaProvider.Codex, "example-model");
            if (!QuotaFormatting.DisplayLines(cap).SequenceEqual(["개인 지출 한도 70%"]) ||
                QuotaFormatting.MinRemainingPercent(cap) != 70)
                throw new Exception("Wrong individual spending limit display");

            QuotaGroup mixed = new("mixed", [new("weekly", 100, null), new("secondary", 99.5, null),
                new("48h", 12.6, null), new("daily", 0.5, null), new("primary", 0, null), new("5h", 1, null)]);
            if (!QuotaFormatting.DisplayLines(mixed).SequenceEqual(["5시간 1%", "추가 >99%", "48h 13%",
                "일간 <1%", "기본 0%", "주간 100%"]))
                throw new Exception("Wrong period label, percentage rounding or stable window order");
            if (QuotaFormatting.PercentLabel(-1) != "0%" || QuotaFormatting.PercentLabel(101) != "100%" ||
                QuotaFormatting.PercentLabel(99) != "99%")
                throw new Exception("Wrong quota percentage at a display boundary");

            foreach (var missing in new QuotaGroup?[] { null, new("empty", []) })
                if (!QuotaFormatting.DisplayLines(missing).SequenceEqual(["—"]) ||
                    QuotaFormatting.MinRemainingPercent(missing) != null)
                    throw new Exception("Missing quota should show a dash and have no gauge value");
            Console.WriteLine("PASS quota period labels, display order, percentage boundaries and gauge values");
        }
        finally { for(int i=0;i<keys.Length;i++)Environment.SetEnvironmentVariable(keys[i],previous[i]); }
    }
}
