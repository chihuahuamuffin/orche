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
    private bool images;
    public string SessionId { get; private set; } = "";

    public NeonClient(string cwd)
    {
        process=LocalCli.Start(LocalCli.Find(true),["acp","--disable-telemetry","--include-default-customizations=false"],cwd);
        stderr=LocalCli.ErrorTail(process);
    }
    internal async Task<IReadOnlyList<ModelChoice>> ListModels(string cwd,CancellationToken ct)
    {
        var info=await OpenSession(cwd,null,ct);
        var choices=ModelOption(info)?["options"]?.AsArray();
        if(choices==null)throw new IOException("Antigravity가 모델 목록을 제공하지 않았습니다.");
        return choices.Select(x=>new ModelChoice(x?["value"]?.ToString()??"",x?["name"]?.ToString()??""))
            .Where(x=>x.Id.Length>0 && x.Name.Length>0).DistinctBy(x=>x.Id).ToArray();
    }
    private static JsonNode? ModelOption(JsonNode info)=>info["configOptions"]?.AsArray().FirstOrDefault(x=>x?["id"]?.ToString()=="model");
    public async Task Connect(string cwd,string? existingSession,ModelChoice selected,CancellationToken ct)
    {
        var info=await OpenSession(cwd,existingSession,ct);
        if(ModelOption(info)?["currentValue"]?.ToString()==selected.Id)return;
        var changed=await Request("session/set_config_option",new {sessionId=SessionId,configId="model",value=selected.Id},ct);
        if(ModelOption(changed)?["currentValue"]?.ToString()!=selected.Id)
            throw new IOException($"Antigravity에서 {selected.Name} 선택을 확인하지 못했습니다.");
    }
    private async Task<JsonNode> OpenSession(string cwd,string? existingSession,CancellationToken ct)
    {
        var init=await Request("initialize",new {protocolVersion=1,clientCapabilities=new {},
            clientInfo=new {name="local-neon-workbench",version="0.1"}},ct);
        var caps=init["agentCapabilities"];
        images=caps?["promptCapabilities"]?["image"]?.GetValue<bool>()==true;
        JsonNode info;
        if (existingSession is null)
        {
            info=await Request("session/new",new {cwd,mcpServers=Array.Empty<object>()},ct);
            SessionId=info["sessionId"]?.GetValue<string>() ?? throw new IOException("Antigravity 세션 ID가 없습니다.");
        }
        else
        {
            if(caps?["loadSession"]?.GetValue<bool>()!=true) throw new IOException("이 Antigravity 버전은 기존 대화를 재개할 수 없습니다.");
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
