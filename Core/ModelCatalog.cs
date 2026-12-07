using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

public sealed record EffortChoice(string Id,string Name)
{
    public override string ToString()=>Name;
}

public sealed record ModelChoice(string Id,string Name,EffortChoice? Effort=null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Provider => Id.StartsWith("codex:",StringComparison.Ordinal)?"Codex":Id.StartsWith("api:",StringComparison.Ordinal)?"OpenAI API":"Antigravity";
    public static ModelChoice DefaultCoordinator { get; }=new("gemini-4-neon","Gemini 4 Neon");
    public static ModelChoice DefaultWorker { get; }=new("gpt-6.2-astra","GPT-6.2 Astra");
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label=>Effort==null?Name:Name+" · "+Effort.Name;
    public override string ToString()=>Name;
}

public sealed record ModelList(IReadOnlyList<ModelChoice> Choices,string? Note=null)
{
    public const string AutoWorkerId = "orche:auto-worker";

    public ModelChoice[] AutoCandidates => Choices.Where(m => m.Id is "gpt-6.2-astra" or "gpt-6.2-sol").ToArray();

    public ModelChoice? AutoWorker => AutoCandidates is {Length: > 0} candidates
        ? new(AutoWorkerId, "자동 (" + string.Join(", ", candidates.OrderBy(m => m.Id)
            .Select(m => m.Id == "gpt-6.2-astra" ? "6.2 Astra" : "6.2 Sol")) + ")") : null;

    public EffortChoice[]? EffortsFor(string id) => id == AutoWorkerId
        ? AutoCandidates.SelectMany(m => Levels.GetValueOrDefault(m.Id) ?? []).DistinctBy(e => e.Id).ToArray()
        : Levels.GetValueOrDefault(id);

    public Dictionary<string,EffortChoice[]> Levels { get; }=new(StringComparer.Ordinal);
}

public static class ModelCatalog
{
    public static ModelList Leaders(ModelList antigravity,ModelList codex)
    {
        var choices=antigravity.Choices.ToList();
        var result=new ModelList(choices,antigravity.Note);
        foreach(var (id,levels) in antigravity.Levels)result.Levels[id]=levels;
        foreach(var model in codex.Choices)
        {
            var id="codex:"+model.Id;
            choices.Add(new(id,"Codex · "+model.Name));
            if(codex.Levels.TryGetValue(model.Id,out var levels))result.Levels[id]=levels;
        }
        foreach(var (id,name) in new[]{("chat-latest","ChatGPT Instant"),("gpt-6.2-astra","GPT-6.2 Astra"),("gpt-6.2-sol","GPT-6.2 Sol")})
            choices.Add(new("api:"+id,"API · "+name));
        return result;
    }
    public static async Task<ModelList> Load(bool coordinator,string stateDirectory,CancellationToken ct)
    {
        string cwd=Path.Combine(stateDirectory,"model-catalog");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            Directory.CreateDirectory(cwd);
            ModelList list;
            if(coordinator)
            {
                using var acp=new NeonClient(cwd);
                list=await acp.ListModels(cwd,timeout.Token,ct);
            }
            else list=await CodexModels(cwd,timeout.Token);
            if(list.Choices.Count==0)throw new IOException("선택 가능한 모델이 없습니다.");
            return list;
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            if(!coordinator && ReadCodexCache() is {Choices.Count:>0} cached)return cached;
            string reason=ex is OperationCanceledException?"응답 시간이 초과됐습니다.":ex.Message;
            return new([],"목록을 불러오지 못했습니다. "+reason);
        }
    }
    private static EffortChoice[] CodexLevels(JsonNode? levels,string field)
        =>(levels as JsonArray??[]).Select(v=>(string?)v?[field]).OfType<string>()
            .Where(id=>!string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)
            .Select(id=>new EffortChoice(id,char.ToUpperInvariant(id[0])+id[1..])).ToArray();
    private static ModelList? ReadCodexCache()
    {
        string home=Environment.GetEnvironmentVariable("CODEX_HOME")??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
        try
        {
            var models=new List<ModelChoice>();
            var result=new ModelList(models,"Codex의 로컬 캐시 목록입니다.");
            var doc=JsonNode.Parse(File.ReadAllBytes(Path.Combine(home,"models_cache.json")));
            foreach(var m in doc?["models"] as JsonArray??[])
            {
                if((string?)m?["visibility"]!="list" || (string?)m["slug"] is not {Length:>0} id || result.Levels.ContainsKey(id))continue;
                models.Add(new(id,(string?)m["display_name"]??id));
                result.Levels[id]=CodexLevels(m["supported_reasoning_levels"],"effort");
            }
            return result;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException){return null;}
    }
    private static async Task<ModelList> CodexModels(string cwd,CancellationToken ct)
    {
        await using var api=new CodexQueries(cwd,ct);
        await api.Initialize();
        var models=new List<ModelChoice>();
        var result=new ModelList(models);
        var seen=new HashSet<string>();
        string? cursor=null;
        do
        {
            var page=await api.Request("model/list",new {cursor,limit=100,includeHidden=false});
            foreach(var m in page["data"]?.AsArray()??new JsonArray())
            {
                var slug=m?["model"]?.ToString()??m?["id"]?.ToString();
                if(string.IsNullOrWhiteSpace(slug) || m?["hidden"]?.GetValue<bool>()==true || result.Levels.ContainsKey(slug))continue;
                models.Add(new(slug,m?["displayName"]?.ToString()??slug));
                result.Levels[slug]=CodexLevels(m?["supportedReasoningEfforts"],"reasoningEffort");
            }
            cursor=page["nextCursor"]?.ToString();
        } while(!string.IsNullOrEmpty(cursor) && seen.Add(cursor));
        return result;
    }
}
