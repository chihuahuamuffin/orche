using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

public sealed record EffortChoice(string Id,string Name)
{
    public override string ToString()=>Name;
}

public sealed record ModelChoice(string Id,string Name,EffortChoice? Effort=null)
{
    public static ModelChoice DefaultCoordinator { get; }=new("gemini-4-neon","Gemini 4 Neon");
    public static ModelChoice DefaultWorker { get; }=new("gpt-6.2-astra","GPT-6.2 Astra");
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label=>Effort==null?Name:Name+" · "+Effort.Name;
    public override string ToString()=>Name;
}

public sealed record ModelList(IReadOnlyList<ModelChoice> Choices,string? Note=null)
{
    public Dictionary<string,EffortChoice[]> Levels { get; }=new(StringComparer.Ordinal);
}

public static class ModelCatalog
{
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
        using var process=LocalCli.Start(LocalCli.Find(false),["app-server","--listen","stdio://"],cwd);
        using var cancel=ct.Register(()=>LocalCli.Stop(process));
        var stderr=LocalCli.ErrorTail(process);
        async Task Send(object msg)
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(msg).AsMemory(),ct);
            await process.StandardInput.FlushAsync(ct);
        }
        async Task<JsonNode> Request(int id,string method,object args)
        {
            await Send(new {id,method,@params=args});
            while(await process.StandardOutput.ReadLineAsync(ct) is string line)
            {
                if(string.IsNullOrWhiteSpace(line))continue;
                var msg=JsonNode.Parse(line);
                if(msg?["id"]?.ToString()!=id.ToString(System.Globalization.CultureInfo.InvariantCulture))continue;
                return msg["result"]??throw new IOException(msg["error"]?["message"]?.ToString()??"Codex 목록 조회 실패");
            }
            throw new IOException("Codex 목록 연결이 종료됐습니다. "+await stderr.WaitAsync(ct));
        }
        try
        {
            await Request(1,"initialize",new {clientInfo=new {name="local-workbench",version="1.0"}});
            await Send(new {method="initialized"});
            var models=new List<ModelChoice>();
            var result=new ModelList(models);
            var seen=new HashSet<string>();
            string? cursor=null;int id=2;
            do
            {
                var page=await Request(id++,"model/list",new {cursor,limit=100,includeHidden=false});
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
        finally{LocalCli.Stop(process);await stderr;}
    }
}
