using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

public sealed record NeonStreamUpdate(string Kind, string? Text = null);

internal sealed class NeonClient : ICoordinator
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
    public async Task<string> Prompt(string text, IReadOnlyList<Attachment> files,CancellationToken ct, Action<NeonStreamUpdate>? onUpdate = null)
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
        var result=await Request("session/prompt",new {sessionId=SessionId,prompt},ct,response,onUpdate);
        if(result["stopReason"]?.ToString()!="end_turn") throw new IOException("지휘 모델 응답 중단: "+result["stopReason"]);
        return response.ToString();
    }
    private async Task<JsonNode> Request(string method, object parameters, CancellationToken ct,StringBuilder? answer=null, Action<NeonStreamUpdate>? onUpdate=null)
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
                    var change=msg["params"]?["update"] as JsonObject;
                    var kind=StringValue(change?["sessionUpdate"]);
                    var content=change?["content"] as JsonObject;
                    var chunk=StringValue(content?["text"]);
                    if(kind=="agent_message_chunk" && StringValue(content?["type"])=="text")
                    {
                        if(chunk is { Length: > 0 })answer?.Append(chunk);
                        onUpdate?.Invoke(new("text",chunk));
                    }
                    else if(onUpdate!=null)
                    {
                        if(kind?.Contains("thought",StringComparison.OrdinalIgnoreCase)==true)
                            onUpdate(new("thought",string.IsNullOrEmpty(chunk) ? StringValue(change?["text"]) : chunk));
                        else
                        {
                            var status=chunk ?? StringValue(change?["text"]) ?? StringValue(change?["status"]);
                            onUpdate(new("status",status is { Length: > 80 } ? status[..80] : status));
                        }
                    }
                }
            }
            else if(msg["id"]?.ToString()==id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                if(msg["error"] is JsonNode err) throw new IOException($"Antigravity {method}: {err["message"]} {err["data"]}");
                return msg["result"]??new JsonObject();
            }
        }
    }
    private static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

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

public sealed class StreamingReportExtractor
{
    private enum Phase { Start, Fence, Object, Key, Colon, Value, SkipValue, Done }
    private enum Token { None, Key, Report, Action, Ignored }

    private Phase phase;
    private Token token, valueToken;
    private int fenceTicks, depth, unicodeDigits, unicodeValue;
    private bool escaped;
    private char highSurrogate;
    private readonly StringBuilder key = new();
    private readonly StringBuilder report = new();
    private readonly StringBuilder action = new();
    private string snapshot = "";

    public string CurrentReport => snapshot.Length == report.Length ? snapshot : snapshot = report.ToString();
    public bool HasReport { get; private set; }
    public string? CompletedAction { get; private set; }

    public void Append(string chunk)
    {
        foreach (char c in chunk)
        {
            if (phase == Phase.Done) return;
            if (token != Token.None) { ReadString(c); continue; }
            if (char.IsWhiteSpace(c) && phase != Phase.Fence) continue;

            switch (phase)
            {
                case Phase.Start:
                    if (c == '\x60') { fenceTicks = 1; phase = Phase.Fence; }
                    else phase = c == '{' ? Phase.Key : Phase.Done;
                    break;
                case Phase.Fence:
                    if (fenceTicks < 3)
                    {
                        if (c == '\x60') fenceTicks++;
                        else phase = Phase.Done;
                    }
                    else if (c == '\n') phase = Phase.Object;
                    break;
                case Phase.Object:
                    phase = c == '{' ? Phase.Key : Phase.Done;
                    break;
                case Phase.Key:
                    if (c == '"') { token = Token.Key; key.Clear(); }
                    else phase = Phase.Done;
                    break;
                case Phase.Colon:
                    phase = c == ':' ? Phase.Value : Phase.Done;
                    break;
                case Phase.Value:
                    phase = Phase.SkipValue;
                    if (c == '"')
                    {
                        token = valueToken;
                        if (token == Token.Report) HasReport = true;
                        break;
                    }
                    goto case Phase.SkipValue;
                case Phase.SkipValue:
                    // Delimiters inside a nested value or a quoted string cannot start a root key.
                    if (c == '"') token = Token.Ignored;
                    else if (c is '{' or '[') depth++;
                    else if (c is '}' or ']') { if (depth == 0) phase = Phase.Done; else depth--; }
                    else if (c == ',' && depth == 0) phase = Phase.Key;
                    break;
            }
        }
    }

    private void ReadString(char c)
    {
        if (unicodeDigits > 0)
        {
            if (!Uri.IsHexDigit(c)) { phase = Phase.Done; return; }
            unicodeValue = (unicodeValue << 4) | Uri.FromHex(c);
            if (--unicodeDigits > 0) return;
            c = (char)unicodeValue;
        }
        else if (escaped)
        {
            escaped = false;
            if (c == 'u') { unicodeDigits = 4; unicodeValue = 0; return; }
            c = c switch
            {
                '"' or '\\' or '/' => c, 'b' => '\b', 'f' => '\f', 'n' => '\n',
                'r' => '\r', 't' => '\t', _ => '\0'
            };
            if (c == '\0') { phase = Phase.Done; return; }
        }
        else if (c == '\\') { escaped = true; return; }
        else if (c == '"')
        {
            if (highSurrogate != 0) { phase = Phase.Done; return; }
            if (token == Token.Action) CompletedAction = action.ToString();
            else if (token == Token.Key)
            {
                string name = key.ToString();
                if (name.Equals("report", StringComparison.OrdinalIgnoreCase))
                {
                    valueToken = Token.Report;
                    report.Clear();
                    snapshot = "";
                    HasReport = false;
                }
                else if (name.Equals("action", StringComparison.OrdinalIgnoreCase))
                {
                    valueToken = Token.Action;
                    action.Clear();
                    CompletedAction = null;
                }
                else valueToken = Token.Ignored;
                phase = Phase.Colon;
            }
            token = Token.None;
            return;
        }
        else if (c < ' ') { phase = Phase.Done; return; }

        if (token == Token.Key) key.Append(c);
        if (token is not (Token.Report or Token.Action)) return;
        var value = token == Token.Report ? report : action;
        if (highSurrogate != 0)
        {
            if (!char.IsLowSurrogate(c)) { phase = Phase.Done; return; }
            value.Append(highSurrogate).Append(c);
            highSurrogate = default;
        }
        else if (char.IsHighSurrogate(c)) highSurrogate = c;
        else if (char.IsLowSurrogate(c)) phase = Phase.Done;
        else value.Append(c);
    }
}
