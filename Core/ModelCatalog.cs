using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

public sealed record ModelChoice(string Id,string Name)
{
    public static ModelChoice DefaultCoordinator { get; }=new("gemini-4-neon","Gemini 4 Neon");
    public static ModelChoice DefaultWorker { get; }=new("gpt-6.2-astra","GPT-6.2 Astra");
    public override string ToString()=>Name;
}

public sealed record ModelList(IReadOnlyList<ModelChoice> Choices,string? Note=null);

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
            IReadOnlyList<ModelChoice> choices;
            if(coordinator)
            {
                using var acp=new NeonClient(cwd);
                choices=await acp.ListModels(cwd,timeout.Token);
            }
            else choices=await CodexModels(cwd,timeout.Token);
            if(choices.Count==0)throw new IOException("선택 가능한 모델이 없습니다.");
            return new(choices);
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            if(!coordinator && ReadCodexCache() is {Count:>0} cached)return new(cached,"Codex의 로컬 캐시 목록입니다.");
            string reason=ex is OperationCanceledException?"응답 시간이 초과됐습니다.":ex.Message;
            return new([],"목록을 불러오지 못했습니다. "+reason);
        }
    }
    private static IReadOnlyList<ModelChoice> ReadCodexCache()
    {
        string home=Environment.GetEnvironmentVariable("CODEX_HOME")??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".codex");
        try
        {
            using var doc=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(home,"models_cache.json")));
            return doc.RootElement.GetProperty("models").EnumerateArray()
                .Where(m=>m.TryGetProperty("visibility",out var v) && v.GetString()=="list")
                .Select(m=>new ModelChoice(m.GetProperty("slug").GetString()!,m.GetProperty("display_name").GetString()!))
                .Where(m=>!string.IsNullOrWhiteSpace(m.Id) && !string.IsNullOrWhiteSpace(m.Name)).DistinctBy(m=>m.Id).ToArray();
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException){return [];}
    }
    private static async Task<IReadOnlyList<ModelChoice>> CodexModels(string cwd,CancellationToken ct)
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
            var seen=new HashSet<string>();
            string? cursor=null;int id=2;
            do
            {
                var page=await Request(id++,"model/list",new {cursor,limit=100,includeHidden=false});
                foreach(var m in page["data"]?.AsArray()??new JsonArray())
                {
                    var slug=m?["model"]?.ToString()??m?["id"]?.ToString();
                    if(!string.IsNullOrWhiteSpace(slug) && m?["hidden"]?.GetValue<bool>()!=true)
                        models.Add(new(slug,m?["displayName"]?.ToString()??slug));
                }
                cursor=page["nextCursor"]?.ToString();
            } while(!string.IsNullOrEmpty(cursor) && seen.Add(cursor));
            return models.DistinctBy(m=>m.Id).ToArray();
        }
        finally{LocalCli.Stop(process);await stderr;}
    }
}
