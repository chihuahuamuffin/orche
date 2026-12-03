using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

internal sealed class NeonClient : IDisposable
{
    private readonly Process process;
    private readonly Task<string> stderr;
    private int nextId;
    private bool initialized,images,supportsLoad;
    public string SessionId { get; private set; } = "";

    public NeonClient(string cwd)
    {
        process=LocalCli.Start(LocalCli.Find(true),["acp","--disable-telemetry","--include-default-customizations=false"],cwd);
        stderr=LocalCli.ErrorTail(process);
    }
    internal async Task<ModelList> ListModels(string cwd,CancellationToken ct,CancellationToken caller)
    {
        var info=await OpenSession(cwd,null,ct);
        var choices=Option(info,"model")?["options"]?.AsArray();
        if(choices==null)throw new IOException("Antigravity가 모델 목록을 제공하지 않았습니다.");
        var models=choices.Select(x=>new ModelChoice(x?["value"]?.ToString()??"",x?["name"]?.ToString()??""))
            .Where(x=>x.Id.Length>0 && x.Name.Length>0).DistinctBy(x=>x.Id).ToArray();
        var result=new ModelList(models);
        foreach(var model in models)
        {
            try
            {
                // The ACP session advertises levels only for its currently selected model.
                info=await SelectModel(info,model,ct);
                result.Levels[model.Id]=((Option(info,"thought_level")?["options"] as JsonArray)??[])
                    .Where(x=>x?["value"]?.ToString() is {Length:>0})
                    .Select(x=>new EffortChoice((string)x!["value"]!, (string?)x["name"]??(string)x["value"]!)).ToArray();
            }
            catch(IOException){/* Keep selectable models even when their levels cannot be queried. */}
            catch(OperationCanceledException) when(!caller.IsCancellationRequested && ct.IsCancellationRequested){break;}
        }
        var unavailable=models.Where(m=>!result.Levels.ContainsKey(m.Id)).Select(m=>m.Name).ToArray();
        return unavailable.Length==0?result:result with {Note="추론 강도 조회 실패 · "+string.Join(", ",unavailable)};
    }
    private static JsonNode? Option(JsonNode info,string id)=>info["configOptions"]?.AsArray().FirstOrDefault(x=>(string?)x?["id"]==id);
    private async Task<JsonNode> SetOption(string key,string value,CancellationToken ct)
    {
        var changed=await Request("session/set_config_option",new {sessionId=SessionId,configId=key,value},ct);
        if((string?)Option(changed,key)?["currentValue"]!=value)throw new IOException($"Antigravity에서 {key} 선택을 확인하지 못했습니다 ({value}).");
        return changed;
    }
    private Task<JsonNode> SelectModel(JsonNode info,ModelChoice model,CancellationToken ct)
        =>(string?)Option(info,"model")?["currentValue"]==model.Id?Task.FromResult(info):SetOption("model",model.Id,ct);
    public async Task Connect(string cwd,string? existingSession,ModelChoice selected,bool restoreDefault,CancellationToken ct)
    {
        string? level=selected.Effort?.Id;
        if(restoreDefault && existingSession!=null && level==null)
        {
            // A resumed ACP session may retain the previous explicit level.
            var fresh=await SelectModel(await OpenSession(cwd,null,ct),selected,ct);
            level=(string?)Option(fresh,"thought_level")?["currentValue"];
        }
        var info=await SelectModel(await OpenSession(cwd,existingSession,ct),selected,ct);
        if(level!=null && (string?)Option(info,"thought_level")?["currentValue"]!=level)
            await SetOption("thought_level",level,ct);
    }
    private async Task<JsonNode> OpenSession(string cwd,string? existingSession,CancellationToken ct)
    {
        if(!initialized)
        {
            var init=await Request("initialize",new {protocolVersion=1,clientCapabilities=new {},
                clientInfo=new {name="local-neon-workbench",version="0.1"}},ct);
            var caps=init["agentCapabilities"];
            images=caps?["promptCapabilities"]?["image"]?.GetValue<bool>()==true;
            supportsLoad=caps?["loadSession"]?.GetValue<bool>()==true;
            initialized=true;
        }
        JsonNode info;
        if (existingSession is null)
        {
            info=await Request("session/new",new {cwd,mcpServers=Array.Empty<object>()},ct);
            SessionId=info["sessionId"]?.GetValue<string>() ?? throw new IOException("Antigravity 세션 ID가 없습니다.");
        }
        else
        {
            if(!supportsLoad) throw new IOException("이 Antigravity 버전은 기존 대화를 재개할 수 없습니다.");
            SessionId=existingSession;
            info=await Request("session/load",new {sessionId=SessionId,cwd,mcpServers=Array.Empty<object>()},ct);
        }
        return info;
    }
    public async Task<string> Prompt(string text, IReadOnlyList<Attachment> files,CancellationToken ct)
    {
        var prompt=new List<object> {new {type="text",text}};
        foreach(var f in files)
        {
            prompt.Add(new {type="text",text=$"첨부: {f.Name}"});
            if(f.IsImage)
            {
                if(!images)throw new IOException("이 지휘 세션에서 이미지 입력을 지원하지 않습니다.");
                prompt.Add(new {type="image",mimeType=f.Mime,data=Convert.ToBase64String(await File.ReadAllBytesAsync(f.Path,ct))});
            }
            else prompt.Add(new {type="text",text=await AttachmentText.Describe(f,ct)});
        }
        var response=new StringBuilder();
        var result=await Request("session/prompt",new {sessionId=SessionId,prompt},ct,response);
        if(result["stopReason"]?.ToString()!="end_turn") throw new IOException("지휘 모델 응답 중단: "+result["stopReason"]);
        return response.ToString();
    }
    private async Task<JsonNode> Request(string method, object parameters, CancellationToken ct,StringBuilder? answer=null)
    {
        var id=++nextId;
        await Write(new {jsonrpc="2.0",id,method,@params=parameters},ct);
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            var line=await process.StandardOutput.ReadLineAsync(ct);
            if(line==null)throw new IOException("Antigravity 연결이 종료됐습니다. "+await stderr.WaitAsync(ct));
            if(string.IsNullOrWhiteSpace(line))continue;
            var msg=JsonNode.Parse(line)??throw new IOException("빈 ACP 메시지");
            string? call=msg["method"]?.ToString();
            if(call!=null)
            {
                if(msg["id"] is JsonNode callId)
                {
                    // Neon coordinates through decisions. The workspace worker owns all tool execution.
                    if(call=="session/request_permission")
                        await Write(new {jsonrpc="2.0",id=callId,result=new {outcome=new {outcome="cancelled"}}},ct);
                    else await Write(new {jsonrpc="2.0",id=callId,error=new {code=-32601,message="Client method unavailable"}},ct);
                }
                else if(call=="session/update" && msg["params"]?["sessionId"]?.ToString()==SessionId)
                {
                    var change=msg["params"]?["update"];
                    if(change?["sessionUpdate"]?.ToString()=="agent_message_chunk" && change["content"]?["type"]?.ToString()=="text")
                        answer?.Append(change["content"]?["text"]?.ToString());
                }
            }
            else if(msg["id"]?.ToString()==id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                if(msg["error"] is JsonNode err) throw new IOException($"Antigravity {method}: {err["message"]} {err["data"]}");
                return msg["result"]??new JsonObject();
            }
        }
    }
    private async Task Write(object data,CancellationToken ct)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(data).AsMemory(),ct);
        await process.StandardInput.FlushAsync(ct);
    }
    public void Stop()=>LocalCli.Stop(process);
    public void Dispose()
    {
        try { Stop(); } finally { process.Dispose(); }
    }
}
