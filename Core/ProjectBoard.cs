namespace LocalWorkbench.Core;

public enum PmState { Queued, Running, Pausing, Paused, Done, NeedsAttention }

public sealed class PmTask
{
    public string Id { get; set; }=Guid.NewGuid().ToString("N");
    public string Title { get; set; }="";
    public long RecoveryVersion {get;set;}
    public bool WaitedForSlot {get;set;}
    public string? ResumeReplyTo {get;set;}
    public string? RecoveryInstruction {get;set;}
    public ChatRecipient? UserRecipient {get;set;}
    public string? UserInstruction {get;set;}
    public Attachment[] UserFiles {get;set;}=[];
    public string? DutyId {get;set;}
    public string Prompt { get; set; }="";
    public Attachment[] Files { get; set; }=[];
    public ModelChoice Coordinator { get; set; }=ModelChoice.DefaultCoordinator;
    public ModelChoice Worker { get; set; }=ModelChoice.DefaultWorker;
    public bool AllowEdits { get; set; }
    public bool ProviderDefault { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public PmState State { get; set; }
}

public sealed class ProjectBoard
{
    public PmWatch Watch {get;set;}=new();
    public List<PmTask> Tasks { get; set; }=[];
    public IEnumerable<PmTask> Queue()=>Tasks.Where(t=>t.State==PmState.Queued);
    public PmTask? Next()=>Tasks.Count(t=>t.State is PmState.Running or PmState.Pausing)<2?Queue().FirstOrDefault():null;

    public void Add(string title,string prompt,Attachment[] files,Conversation owner)
    {
        Tasks.Add(new(){Title=title.Trim(),Prompt=prompt,Files=files,Coordinator=owner.Coordinator,
            Worker=owner.Worker,AllowEdits=owner.AllowFileEdits,ProviderDefault=owner.UseProviderWorkerDefault});
    }
    public void Move(PmTask task,PmTask target)
    {
        if(task==target || task.State!=PmState.Queued || target.State!=PmState.Queued)return;
        int index=Tasks.IndexOf(target);
        if(index<0 || !Tasks.Remove(task))return;
        Tasks.Insert(index,task);
    }
    public void Resume(PmTask task)
    {
        if(task.State is not (PmState.Paused or PmState.NeedsAttention or PmState.Done) || !Tasks.Remove(task))return;
        task.State=PmState.Queued;
        Tasks.Add(task);
    }
}
