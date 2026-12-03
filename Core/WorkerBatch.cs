using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace LocalWorkbench.Core;

public sealed record ProposalFile(string Path,string Before,string After);

public sealed class WorkerRun : INotifyPropertyChanged
{
    public string Id { get; init; }=Guid.NewGuid().ToString("N");
    public required string Title { get; init; }
    public required string Action { get; init; }
    public required string Task { get; init; }
    public string[]? Paths { get; init; }
    public string? SessionId { get; set; }
    public string? TurnId { get; set; }
    public string? StagingDirectory { get; set; }
    public string? WorkingDirectory { get; set; }
    public ProposalFile[]? Manifest { get; set; }
    internal bool IsolatedCheck { get; set; }
    internal string? ReviewProject { get; set; }
    public bool GitWorktree { get; set; }
    public bool Optional { get; init; }
    public bool Moonshot { get; init; }
    internal string? PlannedEffort { get; init; }
    public ModelChoice? AssignedModel { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayTitle => string.Join(" · ", new[]{Title, Moonshot ? "문샷" : null,
        AssignedModel == null ? null : AssignedModel.Effort?.Name ?? "기본값"}.OfType<string>());
    public bool RequiresSelection { get; set; }
    public bool Adopted { get; set; }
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

internal sealed record WorkerEvent(int Index,string? Detail=null,string? Session=null,WorkerAnswer? Answer=null,string? Error=null,bool Cancelled=false,string? Turn=null,bool Wake=false);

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
        if(!allowWrite && jobs.Any(j=>j.Action=="edit"))return "사용자가 읽기 전용으로 설정했습니다. 파일 수정은 실행할 수 없습니다.";
        var assigned=new List<string>();
        foreach(var j in jobs.Where(j=>j.Action is "edit" or "review"))
        {
            if(j.Paths is not {Length:>0})
            {
                if(j.Action=="edit")return "수정할 파일의 프로젝트 상대 경로를 paths에 지정하세요.";
                continue;
            }
            var own=new List<string>();
            foreach(var path in j.Paths)
            {
                if(string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))return "담당 경로는 프로젝트 안의 상대 경로여야 합니다.";
                string full;
                try { full=ProjectWorkspace.Resolve(project,path); }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return ex.Message;}
                if(Directory.Exists(full))return "paths에는 개별 파일을 지정하세요.";
                if(j.Action=="review")continue;
                var normalized=path.Replace('\\','/')+"/";
                if(!j.Optional && assigned.Any(other=>other.StartsWith(normalized,StringComparison.OrdinalIgnoreCase) || normalized.StartsWith(other,StringComparison.OrdinalIgnoreCase)))
                    return "병렬 수정의 담당 경로가 겹칩니다. 범위를 나누거나 순서대로 맡기세요.";
                own.Add(normalized);
            }
            if(!j.Optional)assigned.AddRange(own);
        }
        return null;
    }

    // Producers own independent CLI processes. Only the consumer updates the chat, SQLite and the UI.
    internal static async IAsyncEnumerable<WorkerEvent> Execute(WorkerRun[] jobs,string[] briefs,
        string project,Attachment[] files,RunControl control,[EnumeratorCancellation] CancellationToken ct)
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
                string cwd=job.WorkingDirectory??project;
                await using var turn=new AstraTurn(cwd,detail=>Send(new(index,Detail:detail)),(session,id)=>Send(new(index,Session:session,Turn:id)));
                control.Active[job.Id]=turn;
                WorkerAnswer answer;
                try{answer=await turn.Run(cwd,briefs[index],job.Action=="edit" || job.IsolatedCheck || job.ReviewProject!=null,
                    job.AssignedModel ?? throw new InvalidOperationException("작업 모델이 지정되지 않았습니다."),files,group.Token,job.ReviewProject);}
                finally{control.Active.TryRemove(job.Id,out _);}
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
        void Wake()=>channel.Writer.TryWrite(new(-1,Wake:true));
        control.InputReady+=Wake;
        if(control.HasInput)Wake();
        var producer=Produce();
        try{await foreach(var item in channel.Reader.ReadAllAsync())yield return item;}
        finally{control.InputReady-=Wake;group.Cancel();await producer;}
    }

}
