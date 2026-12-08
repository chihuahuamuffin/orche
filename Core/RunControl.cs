using System.Collections.Concurrent;

namespace LocalWorkbench.Core;

public sealed record AdditionalInstruction(string Id, long Revision, string Text, Attachment[] Files);

public sealed record WorkerPermission(string Worker,string Kind,string Directory,string Details,string Scope)
{
    public string? WorkerId {get;init;}
    public string Id {get;init;}=Guid.NewGuid().ToString("N");
}
public sealed record PermissionAnswer(bool Approved,string? Feedback=null,bool FromProjectManager=false,bool FromLeader=false,ModelChoice? DecisionModel=null,string? Reason=null)
{
    public string Description
    {
        get
        {
            var detail=Feedback??(Approved?"사용자가 요청을 승인했습니다.":"사용자가 요청을 거절했습니다.");
            return string.IsNullOrWhiteSpace(Reason) || Reason==detail ? detail : Reason+"\n"+detail;
        }
    }
}
public sealed class RunControl
{
    private readonly object gate = new();
    private readonly Queue<AdditionalInstruction> input = new();
    private long revision;
    private bool stopped;
    public Func<WorkerPermission,CancellationToken,Task<PermissionAnswer>>? AskPermission {get;set;}
    public Action<WorkerPermission,PermissionAnswer?>? PermissionResolved {get;set;}
    internal event Action? InputReady;
    public long Revision { get { lock (gate) return revision; } }
    public bool Post(string text, Attachment[] files, Action<AdditionalInstruction>? received = null)
    {
        lock (gate)
        {
            if (stopped || string.IsNullOrWhiteSpace(text) && files.Length == 0) return false;
            var instruction = new AdditionalInstruction(Guid.NewGuid().ToString("N"), ++revision, text, files);
            received?.Invoke(instruction); input.Enqueue(instruction);
        }
        InputReady?.Invoke(); return true;
    }
    internal AdditionalInstruction[] Drain()
    {
        lock (gate) { var result = input.ToArray(); input.Clear(); return result; }
    }
    internal bool HasInput { get { lock (gate) return input.Count > 0; } }
    public void Stop() { lock (gate) { stopped = true; input.Clear(); } InputReady?.Invoke(); }
    public bool CanAddress(string id)=>Active.TryGetValue(id,out var turn) && turn.Active;
    public async Task<bool> AddressWorker(string id,string message,Attachment[] files,CancellationToken ct)
    {
        if(!Active.TryGetValue(id,out var turn) || turn.TurnId is not {} expected)return false;
        return await turn.Steer(expected,message,files,ct);
    }
    internal ConcurrentDictionary<string, AstraTurn> Active { get; } = new();
}
