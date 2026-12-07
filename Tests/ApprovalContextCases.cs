using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class ApprovalContextCases
{
    internal static async Task Run(string root)
    {
        foreach (string scenario in new[]{"match","updated","changed-during-review","wrong-thread","wrong-turn","wrong-item","completed","read-only"})
        {
            var patchChanged=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var worker=new AstraTurn(root,_=>{},(_,_)=>{},note=>{if(note=="patch changed")patchChanged.TrySetResult();});
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            bool matched=scenario is "match" or "updated" or "changed-during-review";
            bool asked=false;
            var result=await worker.Run(root,"fixture-patch-"+scenario,true,ModelChoice.DefaultWorker,[],timeout.Token,
                canApproveWrites:scenario!="read-only",ask:async (request,ct)=>{
                    asked=true;
                    var details=JsonNode.Parse(request.Details)!;
                    if (matched)
                    {
                        var changes=details["changes"]!.AsArray();
                        if (changes.Count!=2 || (string?)changes[0]?["path"]!="A.cs" ||
                            (string?)changes[1]?["kind"]?["type"]!="delete" || details["grantRoot"]!=null)
                            throw new Exception("Patch evidence lost its file operations");
                    }
                    else if(details["changes"]!=null)throw new Exception("Unrelated patch evidence used");
                    if(scenario=="changed-during-review")await patchChanged.Task.WaitAsync(ct);
                    return new PermissionAnswer(matched);
                });
            bool shouldAsk=matched || scenario is "wrong-item" or "completed";
            if (asked!=shouldAsk || result.Report!=(matched && scenario!="changed-during-review"?"accept":"decline"))
                throw new Exception("Patch approval correlation failed: "+scenario);
        }
        Console.WriteLine("PASS Codex patch approvals correlate live tool evidence by thread, turn and item");
    }
}
