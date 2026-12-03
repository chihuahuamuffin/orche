using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace LocalWorkbench.Core;

public sealed class WorkerRun : INotifyPropertyChanged
{
    public string Id { get; init; }=Guid.NewGuid().ToString("N");
    public required string Title { get; init; }
    public required string Action { get; init; }
    public required string Task { get; init; }
    public string[]? Paths { get; init; }
    public string? SessionId { get; set; }
    public string? StagingDirectory { get; set; }
    public string? MergeStatus { get; set; }
    private string status="대기", detail="작업자 첫 응답 대기";
    public string Status { get=>status; set=>Set(ref status,value); }
    public string Detail { get=>detail; set=>Set(ref detail,value); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set(ref string field,string value,[CallerMemberName] string? property=null)
    {
        if(field==value)return;
        field=value;
        PropertyChanged?.Invoke(this,new(property));
    }
}

internal sealed record WorkerEvent(int Index,string? Detail=null,string? Session=null,WorkerAnswer? Answer=null,string? Error=null,bool Cancelled=false);

internal static class WorkerBatch
{
    internal const int MaxParallel=9;
    internal static string? Validate(WorkerRun[] jobs,string project,bool allowWrite)
    {
        if(jobs.Length is <1 or >MaxParallel)return $"한 묶음에는 1~{MaxParallel}개 작업을 지정하세요.";
        var titles=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var j in jobs)
        {
            if(j==null || string.IsNullOrWhiteSpace(j.Title) || string.IsNullOrWhiteSpace(j.Task) ||
                j.Action is not ("inspect" or "edit" or "review") || !titles.Add(j.Title.Trim()))
                return "작업마다 구별되는 title, action(inspect/edit/review), 구체적인 task를 지정하세요.";
        }
        if(!jobs.Any(j=>j.Action=="edit"))return null;
        if(!allowWrite)return "사용자가 읽기 전용으로 설정했습니다. 파일 수정은 실행할 수 없습니다.";
        if(jobs.Length==1)return null;
        if(jobs.Any(j=>j.Action!="edit"))return "독립적인 수정끼리만 병렬 실행하고 조사·검증은 수정 전후에 별도로 요청하세요.";
        var assigned=new List<string>();
        foreach(var j in jobs)
        {
            if(j.Paths is not {Length:>0})return "병렬 수정에는 각 작업의 담당 상대 경로 paths가 필요합니다.";
            var own=new List<string>();
            foreach(var path in j.Paths)
            {
                if(string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))return "담당 경로는 프로젝트 안의 상대 경로여야 합니다.";
                var segments=path.Replace('\\','/').TrimEnd('/').Split('/');
                if(segments.Any(s=>s.Length==0 || s is "." or ".." || s.EndsWith('.') || s.EndsWith(' ') || s.IndexOfAny(Path.GetInvalidFileNameChars())>=0))
                    return "담당 경로에 와일드카드, 상위 경로, 빈 경로를 쓸 수 없습니다.";
                string full=project;
                foreach(var segment in segments)
                {
                    full=Path.Combine(full,segment);
                    if((File.Exists(full) || Directory.Exists(full)) && File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint))
                        return "연결 경로의 수정은 한 세션에서 실행하세요.";
                }
                if(Directory.Exists(full))return "병렬 수정의 paths에는 디렉터리 대신 작성할 파일들을 지정하세요.";
                var normalized=string.Join('/',segments)+"/";
                if(assigned.Any(other=>other.StartsWith(normalized,StringComparison.OrdinalIgnoreCase) || normalized.StartsWith(other,StringComparison.OrdinalIgnoreCase)))
                    return "병렬 수정의 담당 경로가 겹칩니다. 범위를 나누거나 순서대로 맡기세요.";
                own.Add(normalized);
            }
            assigned.AddRange(own);
        }
        return null;
    }

    // Producers own independent CLI processes. Only the consumer updates the chat, SQLite and the UI.
    internal static async IAsyncEnumerable<WorkerEvent> Execute(WorkerRun[] jobs,string[] briefs,
        string project,ModelChoice model,Attachment[] files,[EnumeratorCancellation] CancellationToken ct)
    {
        using var group=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var channel=Channel.CreateUnbounded<WorkerEvent>(new(){SingleReader=true});
        async Task RunOne(int index)
        {
            void Send(WorkerEvent item)=>channel.Writer.TryWrite(item);
            try
            {
                group.Token.ThrowIfCancellationRequested();
                var job=jobs[index];
                string cwd=job.StagingDirectory==null?project:Path.Combine(job.StagingDirectory,"after");
                var answer=await AstraClient.Run(cwd,briefs[index],job.Action=="edit",model,files,group.Token,
                    detail=>Send(new(index,Detail:detail)),session=>Send(new(index,Session:session)));
                Send(new(index,Answer:answer));
            }
            catch(Exception) when(group.IsCancellationRequested){Send(new(index,Cancelled:true));}
            catch(Exception ex){Send(new(index,Error:ex.Message));}
        }
        async Task Produce()
        {
            try{await Task.WhenAll(Enumerable.Range(0,jobs.Length).Select(i=>Task.Run(()=>RunOne(i))));}
            finally{channel.Writer.TryComplete();}
        }
        var producer=Produce();
        try{await foreach(var item in channel.Reader.ReadAllAsync())yield return item;}
        finally{group.Cancel();await producer;}
    }

    internal static async Task PrepareEdits(WorkerRun[] jobs,string project,string state,CancellationToken ct)
    {
        foreach(var job in jobs)
        {
            string area=Path.Combine(state,"parallel-edits",job.Id);
            string before=Path.Combine(area,"before"), after=Path.Combine(area,"after");
            Directory.CreateDirectory(before);Directory.CreateDirectory(after);
            job.StagingDirectory=area;
            foreach(string path in job.Paths!)
            {
                ct.ThrowIfCancellationRequested();
                string source=Path.Combine(project,path);
                string original=Path.Combine(before,path), copy=Path.Combine(after,path);
                Directory.CreateDirectory(Path.GetDirectoryName(original)!);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                if(!File.Exists(source))continue;
                using(var input=File.OpenRead(source))
                using(var output=File.Create(original))await input.CopyToAsync(output,ct);
                using(var input=File.OpenRead(original))
                using(var output=File.Create(copy))await input.CopyToAsync(output,ct);
            }
        }
    }
}
