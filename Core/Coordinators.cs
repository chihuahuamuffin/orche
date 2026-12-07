using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

internal static class CoordinatorGuidance
{
    internal const string Judgment = """
        사용자가 제시한 원인과 방법은 검토할 가설로 받아들이세요. 질문의 전제를 증거로 취급하지 말고, 현재 확인할 수 있는 기록과 관찰을 목표에 비추어 먼저 판단하세요. 결론을 좌우할 근거가 부족하면 가능한 범위에서 확인하고 남은 불확실성을 밝히세요.
        목표 달성, 정확성, 비용 또는 재작업에 실질적인 차이가 있을 때만 이견을 제시하세요. 어떤 근거가 결과를 어떻게 바꾸는지와 적절한 대안을 짧게 설명하세요. 사용자가 장단점을 이해하고 선택한 방안은 그대로 진행하고, 그 선택에 영향을 줄 새로운 근거가 생겼을 때만 다시 제기하세요.
        """;
}

internal interface ICoordinator : IDisposable
{
    string SessionId { get; }
    Task Connect(string cwd, string? session, ModelChoice model, bool restoreDefault, CancellationToken ct);
    Task<string> Prompt(string text, IReadOnlyList<Attachment> files, CancellationToken ct, Action<NeonStreamUpdate>? update=null);
    void Stop();
}

internal sealed class CodexCoordinator(string cwd) : ICoordinator
{
    public string SessionId { get; private set; } = "";
    private ModelChoice selected = ModelChoice.DefaultWorker;
    public Task Connect(string directory,string? session,ModelChoice model,bool restoreDefault,CancellationToken ct)
    {
        selected=model with {Id=model.Id["codex:".Length..]};
        SessionId=session??"";
        return Task.CompletedTask;
    }
    public async Task<string> Prompt(string text,IReadOnlyList<Attachment> files,CancellationToken ct,Action<NeonStreamUpdate>? update=null)
    {
        await using var turn=new AstraTurn(cwd,s=>update?.Invoke(new("status",s)),(id,_)=>SessionId=id,s=>update?.Invoke(new("status",s)));
        var answer=await turn.Run(cwd,text,false,selected,[..files],ct,resumeThread:SessionId.Length==0?null:SessionId);
        update?.Invoke(new("text",answer.Report));
        return answer.Report;
    }
    // AstraTurn observes the runner's cancellation token and interrupts its active turn.
    public void Stop() { }
    public void Dispose() { }
}

public sealed class CreditExhaustedException(string code) : Exception((code=="insufficient_quota" ? "OpenAI API 사용 한도에 도달했습니다." : "OpenAI API 크레딧이 소진됐습니다.")+" 지휘를 중지했습니다. 작업 기록은 저장되었습니다. 지휘 모델을 변경하거나 잔액을 확인한 뒤 이어서 요청하세요.");

internal sealed class ApiCoordinator(string key,HttpClient http) : ICoordinator
{
    private ModelChoice selected=null!;
    private readonly List<object> history=[];
    public string SessionId { get; }=Guid.NewGuid().ToString("N");
    public Task Connect(string cwd,string? session,ModelChoice model,bool restoreDefault,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(key))throw new InvalidOperationException("모델 선택창에서 OpenAI API 키를 입력하거나 OPENAI_API_KEY를 설정하세요.");
        selected=model;
        return Task.CompletedTask;
    }

    internal static Exception ApiError(JsonNode? error)
    {
        string? code=(string?)error?["code"]??(string?)error?["type"];
        return code is "credit_balance_exhausted" or "insufficient_quota" ? new CreditExhaustedException(code)
            : new IOException("OpenAI API 요청 실패 · "+(code??(string?)error?["type"]??"알 수 없는 오류"));
    }

    public async Task<string> Prompt(string text,IReadOnlyList<Attachment> files,CancellationToken ct,Action<NeonStreamUpdate>? update=null)
    {
        var content=new List<object>{new {type="input_text",text}};
        foreach(var f in files)
        {
            if(f.IsImage)content.Add(new {type="input_image",image_url=$"data:{f.Mime};base64,"+Convert.ToBase64String(await File.ReadAllBytesAsync(f.Path,ct))});
            else content.Add(new {type="input_text",text=await AttachmentText.Describe(f,ct)});
        }
        var input=new {role="user",content};
        using var request=new HttpRequestMessage(HttpMethod.Post,"https://api.openai.com/v1/responses");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        var body=new Dictionary<string,object> {["model"]=selected.Id["api:".Length..],["stream"]=true,["store"]=false,["input"]=history.Append<object>(input)};
        if(selected.Effort!=null)body["reasoning"]=new {effort=selected.Effort.Id};
        request.Content=JsonContent.Create(body);
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        if(!response.IsSuccessStatusCode)
        {
            var raw=await response.Content.ReadAsStringAsync(ct);
            JsonNode? error;
            try {error=JsonNode.Parse(raw)?["error"];} catch(JsonException){throw new IOException("OpenAI API HTTP "+(int)response.StatusCode);}
            throw ApiError(error);
        }
        using var stream=new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var answer=new StringBuilder();
        while(await stream.ReadLineAsync(ct) is string line)
        {
            if(!line.StartsWith("data:"))continue;
            var data=line[5..].Trim();
            if(data=="[DONE]")break;
            var item=JsonNode.Parse(data);
            switch((string?)item?["type"])
            {
                case "response.output_text.delta":
                    var chunk=(string?)item["delta"];answer.Append(chunk);update?.Invoke(new("text",chunk));break;
                case "response.failed": throw ApiError(item["response"]?["error"]);
                case "error": throw ApiError(item["error"]??item);
                case "response.completed":
                    if(answer.Length==0)throw new IOException("OpenAI API가 빈 응답을 반환했습니다.");
                    var report=answer.ToString();
                    history.Add(input);history.Add(new {role="assistant",content=report});
                    return report;
            }
        }
        throw new IOException("OpenAI API 응답이 완료되기 전에 연결이 종료됐습니다.");
    }
    public void Stop() { }
    public void Dispose() { }
}
