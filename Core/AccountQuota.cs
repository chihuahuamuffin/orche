using System.Globalization;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

public enum QuotaProvider { Antigravity, Codex }
public sealed record QuotaWindow(string Period,double RemainingPercent,DateTimeOffset? ResetsAt);
public sealed record QuotaGroup(string Name,QuotaWindow[] Windows);
public sealed record QuotaSnapshot(DateTimeOffset CheckedAt,QuotaGroup[] Groups)
{
    public QuotaGroup? ForModel(QuotaProvider provider,string modelId)
    {
        if(provider==QuotaProvider.Codex)return Groups.FirstOrDefault(g=>g.Name.Equals(modelId,StringComparison.OrdinalIgnoreCase))
            ??Groups.FirstOrDefault(g=>g.Name.Equals("codex",StringComparison.OrdinalIgnoreCase));
        string? family=modelId.StartsWith("gemini",StringComparison.OrdinalIgnoreCase)?"Gemini":
            modelId.StartsWith("claude",StringComparison.OrdinalIgnoreCase)?"Claude":
            modelId.StartsWith("gpt",StringComparison.OrdinalIgnoreCase)?"GPT":null;
        return family==null?null:Groups.FirstOrDefault(g=>g.Name.Contains(family,StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record QuotaDetail(string Label, QuotaGroup? Group, DateTimeOffset? CheckedAt, string? Error, bool Loading)
{
    public string Format(DateTimeOffset now)
    {
        var lines = new List<string> { Label + " 잔여량" };
        if (Error != null) lines.Add(Error);
        if (Group is { Windows.Length: > 0 })
        {
            foreach (var window in QuotaFormatting.OrderedWindows(Group))
            {
                string reset = "초기화 시각 미제공";
                if (window.ResetsAt is {} time)
                {
                    reset = $"{time.ToLocalTime():MM.dd HH:mm} 초기화";
                    if (window.Period == "weekly")
                        reset += QuotaFormatting.RelativeResetSuffix(time, now);
                }
                lines.Add($"{QuotaFormatting.WindowLabel(window.Period)} {QuotaFormatting.PercentLabel(window.RemainingPercent)} · {reset}");
            }
        }
        else if (CheckedAt.HasValue) lines.Add("이 모델 그룹의 한도가 제공되지 않았습니다.");
        else lines.Add(Loading ? "잔여량 조회 중…" : "조회된 잔여량이 없습니다.");
        if (CheckedAt is {} checkedAt) lines.Add($"마지막 조회 {checkedAt.ToLocalTime():MM.dd HH:mm}");
        return string.Join("\n", lines);
    }
}

public static class QuotaFormatting
{
    internal static string RelativeResetSuffix(DateTimeOffset resetsAt, DateTimeOffset now)
    {
        var remaining = resetsAt - now;
        if (remaining <= TimeSpan.Zero) return "";
        long totalMinutes = (long)Math.Floor(remaining.TotalMinutes);
        if (totalMinutes == 0) return " (1분 미만)";
        long days = totalMinutes / 1440;
        long hours = totalMinutes / 60 % 24;
        long minutes = totalMinutes % 60;
        if (days > 0) return hours > 0 ? $" ({days}일 {hours}시간 후)" : $" ({days}일 후)";
        if (hours > 0) return minutes > 0 ? $" ({hours}시간 {minutes}분 후)" : $" ({hours}시간 후)";
        return $" ({minutes}분 후)";
    }

    public static string WindowLabel(string window) => window switch
    {
        "5h" => "5시간",
        "weekly" => "주간",
        "daily" => "일간",
        "primary" => "기본",
        "secondary" => "추가",
        "individual" => "개인 지출 한도",
        _ => window
    };

    public static string PercentLabel(double remainingPercent) => Math.Clamp(remainingPercent, 0, 100) switch
    {
        > 0 and < 1 => "<1%",
        > 99 and < 100 => ">99%",
        var value => $"{value:0}%"
    };

    public static QuotaWindow[] OrderedWindows(QuotaGroup group) =>
        group.Windows.OrderBy(window => window.Period switch { "5h" => 0, "weekly" => 2, _ => 1 }).ToArray();

    public static string[] DisplayLines(QuotaGroup? group) =>
        group is { Windows.Length: > 0 }
            ? OrderedWindows(group).Select(window => $"{WindowLabel(window.Period)} {PercentLabel(window.RemainingPercent)}").ToArray()
            : ["—"];

    public static double? MinRemainingPercent(QuotaGroup? group) =>
        group is { Windows.Length: > 0 } ? Math.Clamp(group.Windows.Min(window => window.RemainingPercent), 0, 100) : null;
}

public static class AccountQuota
{
    public static async Task<QuotaSnapshot> Read(QuotaProvider provider,string stateDirectory,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token=timeout.Token;
        string cwd=Path.Combine(stateDirectory,"quota");
        Directory.CreateDirectory(cwd);
        if(provider==QuotaProvider.Codex)
        {
            await using var api=new CodexQueries(cwd,token);
            await api.Initialize();
            return ParseCodex(await api.Request("account/rateLimits/read",new {}));
        }
        string agy=LocalCli.Find(true);
        // Older CLIs can interpret an unknown positional subcommand as a prompt.
        // Probe local help before choosing the native command or their built-in slash command.
        bool native;
        using(var help=LocalCli.Start(agy,["--help"],cwd))
        {
            using var cancel=token.Register(()=>LocalCli.Stop(help));
            help.StandardInput.Close();
            var output=help.StandardOutput.ReadToEndAsync(token);
            var error=help.StandardError.ReadToEndAsync(token);
            await help.WaitForExitAsync(token);
            string options=await output+"\n"+await error;
            native=System.Text.RegularExpressions.Regex.IsMatch(options,@"(?m)^[ \t]+usage[ \t]+\S");
        }
        string[] args=native?["usage","--json"]:["--print","/usage","--output-format","json"];
        using var process=LocalCli.Start(agy,args,cwd);
        using var stop=token.Register(()=>LocalCli.Stop(process));
        var stderr=LocalCli.ErrorTail(process);
        try
        {
            process.StandardInput.Close();
            string output=await process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            if(process.ExitCode!=0)throw new IOException("Antigravity 로그인과 CLI 연결을 확인하세요.");
            return ParseAntigravity(JsonNode.Parse(output));
        }
        finally { LocalCli.Stop(process);await stderr; }
    }

    internal static QuotaSnapshot ParseAntigravity(JsonNode? response)
    {
        var result=new List<QuotaGroup>();
        foreach(var group in response?["command"]?["data"]?["groups"] as JsonArray??[])
        {
            if(group?["name"]?.GetValue<string>() is not {Length:>0} name)continue;
            var windows=new List<QuotaWindow>();
            foreach(var bucket in group["buckets"] as JsonArray??[])
            {
                if(bucket?["window"]?.GetValue<string>() is not {Length:>0} period ||
                    !Number(bucket["remaining_fraction"],1,out var fraction))continue;
                DateTimeOffset? reset=DateTimeOffset.TryParse((string?)bucket["reset_time"],CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,out var parsed) && parsed>DateTimeOffset.UnixEpoch?parsed:null;
                windows.Add(new(period,fraction*100,reset));
            }
            if(windows.Count>0)result.Add(new(name,windows.ToArray()));
        }
        return Snapshot(result);
    }

    internal static QuotaSnapshot ParseCodex(JsonNode? response)
    {
        var groups=new Dictionary<string,QuotaGroup>(StringComparer.OrdinalIgnoreCase);
        void ReadGroup(string name,JsonNode? data)
        {
            var windows=CodexWindows(data);
            if(windows.Length>0)groups[name]=new(name,windows);
        }
        var legacy=response?["rateLimits"];
        ReadGroup((string?)legacy?["limitId"]??"codex",legacy);
        if(response?["rateLimitsByLimitId"] is JsonObject buckets)
            foreach(var (id,data) in buckets)ReadGroup(id,data);
        return Snapshot(groups.Values.ToList());
    }
    private static QuotaWindow[] CodexWindows(JsonNode? account)
    {
        var windows=new List<QuotaWindow>();
        foreach(string key in new[]{"primary","secondary"})
        {
            var window=account?[key];
            if(window==null || !Number(window["usedPercent"],100,out var used))continue;
            string period=(int?)window["windowDurationMins"] switch
            {
                10080=>"weekly", 300=>"5h", 1440=>"daily",
                int mins when mins>0 && mins%60==0=>$"{mins/60}h",
                int mins when mins>0=>$"{mins}m", _=>key
            };
            windows.Add(new(period,100-used,ResetTime(window)));
        }
        if(account?["individualLimit"] is {} cap && Number(cap["remainingPercent"],100,out var remaining))
            windows.Add(new("individual",remaining,ResetTime(cap)));
        return windows.ToArray();
    }
    private static DateTimeOffset? ResetTime(JsonNode window)
    {
        long? unix=(long?)window["resetsAt"];
        return unix is >0 and <=253402300799?DateTimeOffset.FromUnixTimeSeconds(unix.Value):null;
    }
    private static bool Number(JsonNode? node,double maximum,out double value)
    {
        value=0;
        return node is JsonValue n && n.TryGetValue(out value) && value>=0 && value<=maximum;
    }
    private static QuotaSnapshot Snapshot(List<QuotaGroup> groups)=>groups.Count>0
        ?new(DateTimeOffset.UtcNow,groups.ToArray()):throw new InvalidDataException("잔여 한도 정보가 없습니다.");
}
