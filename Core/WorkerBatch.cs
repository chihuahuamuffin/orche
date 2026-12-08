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
    internal bool KeepOutput { get; init; }
    internal bool IsolatedCheck { get; set; }
    internal string? ReviewProject { get; set; }
    public bool GitWorktree { get; set; }
    public bool Optional { get; init; }
    public bool Moonshot { get; init; }
    internal string? PlannedModel { get; init; }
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
    private string publicUpdate="";
    public string PublicUpdate { get=>publicUpdate; set=>Set(ref publicUpdate,value); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set(ref string field,string value,[CallerMemberName] string? property=null)
    {
        if(field==value)return;
        field=value;
        PropertyChanged?.Invoke(this,new(property));
    }
}

internal sealed record PermissionReview(WorkerPermission Request,CancellationToken Token)
{
    // The leader may decline and suggest an in-sandbox alternative. Only the user can grant permission.
    internal TaskCompletionSource<string?> Alternative {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal PermissionAnswer? Decision {get;set;}
    internal volatile bool Handled;
    internal string? Reason {get;set;}
    internal string Strategy {get;set;}="other";
    internal async Task<PermissionAnswer> Resolve(Func<WorkerPermission,CancellationToken,Task<PermissionAnswer>> user)
    {
        using var dialog=CancellationTokenSource.CreateLinkedTokenSource(Token);
        var grace=Task.Delay(TimeSpan.FromSeconds(8),dialog.Token);
        await Task.WhenAny(Alternative.Task,grace).WaitAsync(Token);
        Token.ThrowIfCancellationRequested();
        if(Alternative.Task.IsCompletedSuccessfully)
        {
            dialog.Cancel();
            string? early=Alternative.Task.Result;
            return early!=null?new(false,early,FromLeader:true,Reason:Reason):await user(Request,Token);
        }
        var manual=user(Request,dialog.Token);
        try
        {
            await Task.WhenAny(manual,Alternative.Task).WaitAsync(Token);
            Token.ThrowIfCancellationRequested();
            if(manual.IsCompleted)return await manual;
            string? alternative=await Alternative.Task;
            return alternative==null?await manual:new(false,alternative,FromLeader:true,Reason:Reason);
        }
        finally{dialog.Cancel();}
    }
}
internal sealed record WorkerEvent(int Index,string? Detail=null,string? Session=null,WorkerAnswer? Answer=null,string? Error=null,bool Cancelled=false,string? Turn=null,bool Wake=false,string? PublicUpdate=null,PermissionReview? Permission=null,string? Resolution=null,string? ActionInfo=null,bool FailedAction=false);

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
        string project,Attachment[] files,RunControl control,[EnumeratorCancellation] CancellationToken ct,
        Action<Action<WorkerRun,string,Attachment[]>>? registerStart=null,CompletionCriterion[]? criteria=null)
    {
        using var group=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var channel=Channel.CreateUnbounded<WorkerEvent>(new(){SingleReader=true});
        async Task RunOne(int index,WorkerRun job,string brief,Attachment[] inputFiles)
        {
            void Send(WorkerEvent item)=>channel.Writer.TryWrite(item);
            try
            {
                group.Token.ThrowIfCancellationRequested();
                string cwd=job.WorkingDirectory??project;
                async Task<PermissionAnswer> Review(WorkerPermission request,CancellationToken token)
                {
                    request=request with {WorkerId=job.Id};
                    var review=new PermissionReview(request,token);
                    Send(new(index,Permission:review));
                    PermissionAnswer? resolved=null;
                    try{resolved=await review.Resolve(control.AskPermission!);}
                    finally{control.PermissionResolved?.Invoke(request,resolved);}
                    var answer=resolved;
                    review.Decision=answer;
                    review.Handled=true;
                    Send(new(index,Permission:review,Resolution:answer.FromProjectManager?(answer.Approved?"PM 자동 승인":"PM 대안 전달"):answer.Approved?"사용자 승인":
                        answer.FromLeader?"대안 선택":"사용자 거절"));
                    return answer;
                }
                AstraTurn OpenTurn()=>new AstraTurn(cwd,detail=>Send(new(index,Detail:detail)),(session,id)=>Send(new(index,Session:session,Turn:id)),
                    update=>Send(new(index,Detail:"진행 설명 도착",PublicUpdate:update)),(info,failed)=>Send(new(index,ActionInfo:info,FailedAction:failed)));
                await using var turn=OpenTurn();
                control.Active[job.Id]=turn;
                WorkerAnswer answer;
                try{answer=await turn.Run(cwd,brief,job.Action=="edit" || job.IsolatedCheck || job.ReviewProject!=null,
                    job.AssignedModel ?? throw new InvalidOperationException("작업 모델이 지정되지 않았습니다."),inputFiles,group.Token,job.ReviewProject,ask:control.AskPermission==null?null:Review,workerTitle:job.Title,canApproveWrites:job.Action=="edit");}
                finally{control.Active.TryRemove(job.Id,out _);}
                if(job.Action=="review" && job.WorkingDirectory!=null && criteria!=null &&
                    WorkbenchRunner.ReadReview(answer.Report).Checks is {} checks)
                {
                    string directory=job.ReviewProject??cwd;
                    foreach(var criterion in criteria.Where(c=>c.Required && c.Kind=="command" &&
                        checks.Any(check=>check.Criterion==c.Id && check.Status is ("pass" or "fail"))))
                    {
                        var receipts=answer.Commands.Where(r=>RunLedger.SameDirectory(r.Directory,directory)).ToList();
                        if(receipts.Any(r=>RunLedger.MatchesCommand(r.Command,criterion.Method)))continue;
                        // Only repeat a build actually attempted as part of a compound invocation.
                        if(!receipts.Any(r=>RunLedger.ContainsCommandStep(r.Command,criterion.Method)))continue;
                        Send(new(index,Detail:"필수 빌드 단독 검증 · "+criterion.Id));
                        try
                        {
                            await using var verify=OpenTurn();
                            control.Active[job.Id]=verify;
                            string single="ORCHE_STANDALONE_CHECK\n직전 보고에서 단독 종료 기록이 누락됐습니다. "+
                                "이 검증만 수행하세요. 전후 점검이나 출력 필터를 붙이지 말고 지정된 workdir에서 method 원문만 한 번 실행하세요. "+
                                "실행 중이면 종료까지 기다리세요. 권한이 없거나 실행할 수 없으면 그대로 보고하세요.\n"+
                                System.Text.Json.JsonSerializer.Serialize(new{workdir=directory,method=criterion.Method});
                            var verified=await verify.Run(cwd,single,true,job.AssignedModel!,[],group.Token,job.ReviewProject,
                                resumeThread:answer.Session,ask:control.AskPermission==null?null:Review,workerTitle:job.Title);
                            answer.Commands.AddRange(verified.Commands.Where(r=>RunLedger.SameDirectory(r.Directory,directory) &&
                                RunLedger.MatchesCommand(r.Command,criterion.Method)));
                        }
                        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
                        {
                            Send(new(index,ActionInfo:"단독 검증 기록 없음 · "+ex.Message,FailedAction:true));
                        }
                        finally{control.Active.TryRemove(job.Id,out _);}
                    }
                }
                Send(new(index,Answer:answer));
            }
            catch(Exception) when(group.IsCancellationRequested){Send(new(index,Cancelled:true));}
            catch(Exception ex){Send(new(index,Error:ex.Message));}
        }
        var producers=new List<Task>();
        int outstanding=0;
        void Start(WorkerRun job,string brief,Attachment[] inputFiles)
        {
            int index=producers.Count;
            outstanding++;
            producers.Add(Task.Run(()=>RunOne(index,job,brief,inputFiles)));
        }
        for(int i=0;i<jobs.Length;i++)Start(jobs[i],briefs[i],files);
        registerStart?.Invoke(Start);
        void Wake()=>channel.Writer.TryWrite(new(-1,Wake:true));
        control.InputReady+=Wake;
        if(control.HasInput)Wake();
        try
        {
            while(outstanding>0)
            {
                var item=await channel.Reader.ReadAsync(ct);
                if(item.Answer!=null || item.Error!=null || item.Cancelled)outstanding--;
                yield return item;
            }
        }
        finally{control.InputReady-=Wake;group.Cancel();await Task.WhenAll(producers);}
    }
}
