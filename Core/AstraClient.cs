using System.Text;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

internal static class AttachmentText
{
    internal static async Task<string> Describe(Attachment file,CancellationToken ct)
    {
        if (!file.Mime.StartsWith("text/",StringComparison.Ordinal))
            return $"{file.Name} — 로컬 첨부 경로: {file.Path}. 바이너리 파일의 내용은 확인 가능한 경우만 보고하세요.";
        using var reader=new StreamReader(file.Path,Encoding.UTF8,detectEncodingFromByteOrderMarks:true);
        char[] buffer=new char[24001];
        var n=await reader.ReadBlockAsync(buffer,ct);
        return $"{file.Name}\n"+new string(buffer,0,Math.Min(n,24000))+(n>24000?"\n[앞 24,000자만 포함]":"");
    }
}

internal sealed record WorkerAnswer(string Session,string Report);

internal static class AstraClient
{
    public static async Task<WorkerAnswer> Run(string project,string instruction,bool write,ModelChoice model,
        IReadOnlyList<Attachment> files,CancellationToken ct,Action<string> activity,Action<string>? connected=null)
    {
        var args=new List<string>{"exec","--json","--color","never","--skip-git-repo-check",
            "--model",model.Id,"--sandbox",write?"workspace-write":"read-only"};
        var input=new StringBuilder(instruction);
        foreach(var file in files)
        {
            if(file.IsImage){args.Add("--image");args.Add(file.Path);input.AppendLine().Append($"이미지 {file.Name} (첨부 순서 유지)");}
            else input.AppendLine().Append(await AttachmentText.Describe(file,ct));
        }
        args.Add("-");
        using var p=LocalCli.Start(LocalCli.Find(false),args,project);
        using var cancel=ct.Register(()=>LocalCli.Stop(p));
        var stderr=LocalCli.ErrorTail(p);
        try
        {
            await p.StandardInput.WriteAsync(input.ToString().AsMemory(),ct);
            p.StandardInput.Close();
            string? session=null, error=null, report=null;
            bool completed=false;
            while(await p.StandardOutput.ReadLineAsync(ct) is string line)
            {
                if(string.IsNullOrWhiteSpace(line))continue;
                var ev=JsonNode.Parse(line);
                if(ev is JsonObject json && PublicActivity(json) is string detail)activity(detail);
                switch(ev?["type"]?.ToString())
                {
                    case "thread.started":
                        session=ev["thread_id"]?.ToString();
                        if(!string.IsNullOrWhiteSpace(session))connected?.Invoke(session);
                        break;
                    case "item.completed":
                        if(ev["item"]?["type"]?.ToString()=="agent_message")
                            report=ev["item"]?["text"]?.ToString();
                        break;
                    case "turn.completed":completed=true;break;
                    case "turn.failed":error=ev["error"]?["message"]?.ToString()??"작업 모델 실행 실패";break;
                    case "error":error=ev["message"]?.ToString()??"작업 모델 오류";break;
                }
            }
            await p.WaitForExitAsync(ct);
            ct.ThrowIfCancellationRequested();
            var diagnostics=await stderr;
            if(p.ExitCode!=0 || !completed || string.IsNullOrWhiteSpace(session) || string.IsNullOrWhiteSpace(report))
                throw new IOException(error??(!string.IsNullOrWhiteSpace(diagnostics)?diagnostics:"작업 모델이 완료 이벤트와 작업 보고를 반환하지 않았습니다."));
            return new(session,report);
        }
        finally { LocalCli.Stop(p); }
    }

    // Read only documented, user-facing exec events. Tool arguments, command output
    // and provider-specific raw payloads do not belong in the activity feed.
    private static string? PublicActivity(JsonObject ev)
    {
        var type=ev["type"]?.ToString();
        if(type=="thread.started")return "작업자 세션 연결됨";
        if(type=="turn.started")return "작업자가 요청을 받았습니다";
        if(type is not ("item.started" or "item.updated" or "item.completed") || ev["item"] is not JsonObject item)return null;
        var ended=type=="item.completed";
        var status=item["status"]?.ToString();
        string outcome=!ended?"중":status=="failed"?"실패":"종료";
        return item["type"]?.ToString() switch
        {
            "command_execution" when ended && item["exit_code"] is JsonValue code && code.TryGetValue<int>(out var exit)
                =>"명령 종료 · 종료 코드 "+exit,
            "command_execution"=>"명령 실행 "+outcome,
            "mcp_tool_call"=>"도구 호출 "+outcome+(item["tool"] is JsonValue tool?" · "+Compact(tool.ToString()):""),
            "file_change"=>"파일 변경 "+outcome+(item["changes"] is JsonArray changes?$" · {changes.Count}개 파일":""),
            "web_search"=>"웹 검색 "+outcome,
            "todo_list"=>"작업 목록 갱신",
            "reasoning" when item["text"] is JsonValue text && text.TryGetValue<string>(out var summary) && !string.IsNullOrWhiteSpace(summary)
                =>"진행 요약 · "+Compact(summary),
            _=>null
        };
    }
    private static string Compact(string value)
    {
        var text=value.ReplaceLineEndings(" ").Trim();
        if(text.Length<=240)return text;
        int end=char.IsHighSurrogate(text[239])?239:240;
        return text[..end]+"…";
    }
}
