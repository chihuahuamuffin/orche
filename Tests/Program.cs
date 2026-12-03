using LocalWorkbench.Core;
using System.Text;
using System.Text.Json;

if(Path.GetFileName(Environment.CurrentDirectory)=="quota" &&
    args.FirstOrDefault() is "--help" or "usage" or "--print" or "app-server")
{
    await QuotaCases.Provider(args,Environment.GetEnvironmentVariable("ORCHE_QUOTA_FIXTURE")??Environment.CurrentDirectory);
    return;
}
if(args.FirstOrDefault()=="acp" && Environment.GetEnvironmentVariable("ORCHE_STEER_TEST")!=null){await SteeringCases.Coordinator();return;}
if(args.FirstOrDefault()=="app-server"){await MockAppServer.Serve();return;}
if(args.FirstOrDefault() is "acp" or "exec")
{
    if(Environment.GetEnvironmentVariable("ORCHE_REVIEW_CASE")!=null)await CompletionCases.Run(args);
    else await ParallelRuns.Provider(args);
    return;
}

void Check(bool condition,string name)
{
    if(!condition)throw new InvalidOperationException(name);
    Console.WriteLine("PASS "+name);
}
var previousP4=Environment.GetEnvironmentVariable("P4PORT");
Environment.SetEnvironmentVariable("P4PORT","127.0.0.1:1");
var root=Directory.CreateTempSubdirectory("workbench-diff-").FullName;
try
{
    var file=Path.Combine(root,"modified.cs");
    await File.WriteAllTextAsync(file,"my unsaved local edit\nfirst\nkeep\nold");
    var unchanged=Path.Combine(root,"user-only.txt");
    await File.WriteAllTextAsync(unchanged,"existing uncommitted text");
    var deleted=Path.Combine(root,"gone.txt");
    await File.WriteAllTextAsync(deleted,"removed");
    var before=await WorkspaceSnapshot.CaptureAsync(root,default);
    var stamp=File.GetLastWriteTimeUtc(file);
    await File.WriteAllTextAsync(file,"my unsaved local edit\nfirst\nkeep\nnew");
    File.SetLastWriteTimeUtc(file,stamp);
    File.Delete(deleted);
    await File.WriteAllTextAsync(Path.Combine(root,"added.txt"),"added");
    var diff=before.Compare(await WorkspaceSnapshot.CaptureAsync(root,default));
    Check(diff.Files.Count==3 && diff.Files.All(f=>f.Path!="user-only.txt"),"unchanged dirty files are excluded");
    var patch=diff.Files.Single(f=>f.Path=="modified.cs");
    Check(patch.Added==1 && patch.Removed==1 && patch.Patch.Contains("-old") && patch.Patch.Contains("+new") && !patch.Patch.Contains("+my unsaved"),"same-size same-time working copy comparison");
    Check(diff.Files.Single(f=>f.Path=="added.txt").Added==1 && diff.Files.Single(f=>f.Path=="gone.txt").Removed==1,"additions and deletions");
    var later=await WorkspaceSnapshot.CaptureAsync(root,default);
    Check(later.Compare(await WorkspaceSnapshot.CaptureAsync(root,default)).Files.Count==0,"next request starts from the current working tree");
    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    string korean=Path.Combine(root,"legacy.cs");
    await File.WriteAllTextAsync(korean,"// 창 모드",Encoding.GetEncoding(949));
    var koreanBefore=await WorkspaceSnapshot.CaptureAsync(root,default);
    await File.WriteAllTextAsync(korean,"// 화면 모드",Encoding.GetEncoding(949));
    var koreanPatch=koreanBefore.Compare(await WorkspaceSnapshot.CaptureAsync(root,default)).Files.Single();
    Check(koreanPatch.Patch.Contains("-// 창 모드") && koreanPatch.Patch.Contains("+// 화면 모드"),"legacy Korean source code remains readable");
    var manyBefore=await WorkspaceSnapshot.CaptureAsync(root,default);
    for(int i=0;i<302;i++)await File.WriteAllTextAsync(Path.Combine(root,$"many-{i:D3}.txt"),"");
    var many=manyBefore.Compare(await WorkspaceSnapshot.CaptureAsync(root,default));
    Check(many.FileCount==302 && many.Files.Count==300,"full file count survives the display limit");
    var legacy=JsonSerializer.Deserialize<ChatLine>("""{"Author":"나","Kind":"요청","Text":"기존 요청"}""");
    Check(legacy is {Changes:null,Checks:null},"legacy reports never fabricate diff or checks");
    var request=new ChatLine("나","요청","1"){Changes=diff};
    using var store=new ConversationStore(Path.Combine(root,"test-state"));
    store.Save(new(){Project=root,Messages=[request,new("검증 Astra","작업 보고","확인"){Checks=[new("결과","pass","실제 관찰")]}]});
    var saved=store.Load().Single();
    Check(saved.Messages[0].Changes?.Files.Count==3 && saved.Messages[1].Checks?[0].Status=="pass","SQLite round-trip retains per-request evidence");
    var oldChat=JsonSerializer.Deserialize<Conversation>("""{"Title":"기존 대화"}""")!;
    Check(oldChat.Coordinator==ModelChoice.DefaultCoordinator && oldChat.Worker==ModelChoice.DefaultWorker,"old conversations retain their original model defaults");
    Check(saved.Messages[1].IsReviewReport && new ChatLine("Neon","위임 · 구현 Astra","").IsEditAssignment,"old review and edit messages retain their roles");
    var carbon=new ModelChoice("gemini-4-carbon","Gemini 4 Carbon");
    var sol=new ModelChoice("gpt-6.2-sol","GPT-6.2 Sol");
    saved.Coordinator=carbon;
    saved.Worker=sol;
    saved.Messages.Add(new(carbon.Name,"위임 · 구현",""){Model=carbon,WorkAction="edit"});
    saved.Messages.Add(new(sol.Name,"작업 보고",""){Model=sol,WorkAction="review"});
    store.Save(saved);
    var selected=store.Load().Single();
    Check(selected.Coordinator==carbon && selected.Worker==sol,"both role selections survive reopening the conversation");
    Check(selected.Messages[2].IsEditAssignment && selected.Messages[3].IsReviewReport,"new reports are classified by action with alternate models");
    selected.Coordinator=ModelChoice.DefaultCoordinator;
    selected.Worker=ModelChoice.DefaultWorker;
    store.Save(selected);
    var history=store.Load().Single().Messages;
    Check(history[2].Model==carbon && history[3].Model==sol,"changing models preserves historical report attribution");
    ProjectReconnectCases.Verify(root);
    NotificationCases.Verify();
    await WorkspaceCases.VerifyScopedEdit(root);
    await WorkspaceCases.VerifyConcurrentEdits(root);
    await QuotaCases.Verify(root);
    await ParallelRuns.Verify(root);
    await CompletionCases.Run([]);
    await WorkspaceCases.Verify(root);
    await SteeringCases.Verify(root);
}
finally
{
    Environment.SetEnvironmentVariable("P4PORT",previousP4);
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    // Git object files in the disposable fixture are read-only on Windows.
    foreach(var file in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories))
        if(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly))File.SetAttributes(file,File.GetAttributes(file)&~FileAttributes.ReadOnly);
    Directory.Delete(root,true);
}
