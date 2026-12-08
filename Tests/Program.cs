using LocalWorkbench.Core;
using System.Text;
using System.Text.Json;

if(args.FirstOrDefault()=="exec" && args.Contains("--ephemeral"))
{
    Console.InputEncoding=Console.OutputEncoding=new UTF8Encoding(false);
    var prompt=await Console.In.ReadToEndAsync();
    bool title=prompt.StartsWith("첫 사용자 요청");
    if(Environment.GetEnvironmentVariable("ORCHE_TEST_STATE") is {} fixture)
        File.AppendAllText(Path.Combine(fixture,title?"title.calls":"suggestion.calls"),"1\n");
    Console.WriteLine(title?"대기열 소유권 확인":"검토 근거를 더 알려줘.");
    return;
}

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

if(args is ["--mirror-fixture" or "--ordinary-badge-fixture",var mirrorState,var mirrorProject])
{
    using var db=new ConversationStore(mirrorState);
    var pm=new Conversation{Project=mirrorProject,Title="프로젝트 PM",Board=new(),UnreadResultTag="pm"};
    pm.Board.Watch.Events=false;pm.Board.Watch.ChecksPerDay=0;
    var child=new Conversation{Project=mirrorProject,Title="스크롤 검증",Status="완료",UnreadResultTag="child"};
    var result=new ChatLine("실행기","작업 완료","스크롤 검증 결과"){PmUnread=true};
    child.Messages.Add(result);
    pm.Messages.Add(new("실행기","작업 완료",result.Text){Time=result.Time.AddSeconds(-2),PmSessionIds=[child.Id],PmSourceMessageKey=result.NavigationKey,PmEventKey="mirror",PmUnread=true});
    pm.Messages.Add(new("실행기","독립 보고","별도 작업의 결과"){Time=result.Time.AddSeconds(-1),PmEventKey="other",PmUnread=true});
    if(args[0]=="--ordinary-badge-fixture"){child.UnreadResultTag=null;result.PmUnread=false;pm.Messages[0].PmUnread=false;}
    db.Save(pm);db.Save(child);return;
}
if(args is ["--unread-nav-fixture",var navState,var navProject])
{
    using var db=new ConversationStore(navState);
    var pm=new Conversation{Project=navProject,Title="프로젝트 PM",Board=new(),UnreadResultTag="unread"};
    pm.Board.Watch.Events=false;pm.Board.Watch.ChecksPerDay=0;
    pm.Board.Watch.Reports.Add(new("scheduled-test","스크롤 유지 확인",pm.Id,DateTimeOffset.Now.AddSeconds(9)));
    var start=DateTimeOffset.Now.AddHours(-2);
    for(int i=0;i<80;i++)
        pm.Messages.Add(new("실행기","작업 완료","진척 보고 "+i+(i==79?"\n"+string.Join("\n",Enumerable.Repeat("마지막 보고의 상세",100)):"")){
            Time=start.AddMinutes(i),PmEventKey="test-report-"+i,PmUnread=i is 20 or 60,
            ReportUpdatedAt=i==60?DateTimeOffset.Now:null});
    db.Save(pm);return;
}
if(args is ["--check-mark-read",var readState])
{
    using var db=new ConversationStore(readState);
    var pm=db.Load().Single(c=>c.Board!=null);
    if(pm.UnreadResultTag!=null || pm.Messages.Any(m=>m.PmUnread))throw new Exception("Expected all reports read");
    return;
}
if(args is ["--pm-interrupted-fixture",var interruptedState,var path])
{
    using var db=new ConversationStore(interruptedState);
    var chat=new Conversation{Project=path,Title="중단 복구 테스트",Status="구현 중",PmRunKey="interrupted-test-run"};
    chat.Messages.Add(new("나","요청","조사를 이어가세요."));
    var pm=new Conversation{Project=path,Title="프로젝트 PM",Board=new()};
    pm.Board.Tasks.Add(new(){Id=chat.Id,Title=chat.Title,State=PmState.Running});
    pm.Board.Watch.ChecksPerDay=0;pm.Board.Watch.Events=true;
    db.Save(chat);db.Save(pm);return;
}
if(args is ["--pm-links-fixture",var linkState,var project])
{
    using var db=new ConversationStore(linkState);
    var investigation=new Conversation{Project=project,Title="팝업 미종료 원인 파악",Status="완료"};
    var merge=new Conversation{Project=project,Title="KR 머지 범위 결정",Status="미해결"};
    merge.Messages.Add(new("나","요청","서버 패킷 포함 여부를 결정해 주세요."));
    var pm=new Conversation{Project=project,Title="프로젝트 PM",Board=new()};
    pm.Board.Tasks.Add(new(){Id=investigation.Id,Title=investigation.Title,State=PmState.Paused});
    investigation.Status="중지됨";
    investigation.Messages.Add(new("나","요청","팝업 중단 지점을 확인합니다."));
    pm.Board.Tasks.Add(new(){Id=merge.Id,Title=merge.Title,State=PmState.NeedsAttention});
    var watch=pm.Board.Watch;
    watch.Incidents[merge.Id]=new(merge.Id,"미해결","보고",0){Attention=true,Decision=string.Concat(Enumerable.Repeat("서버 패킷과 아트 스트림 포함 범위를 확인해 주세요. ",20))};
    watch.Events=false;watch.ChecksPerDay=0;watch.Last=DateTimeOffset.Now;
    watch.Report=$"'{investigation.Title}' 세션이 재개되었습니다. '{merge.Title}' 세션은 결정을 기다립니다.";
    // Historic chat has no incident or structured reference. The latest board report uses the ID after a rename.
    pm.Messages.Add(new("Gemini","PM 확인 필요",watch.Report));
    watch.Report="머지 범위 결정이 필요합니다.";watch.ReportSessionIds=[merge.Id];
    db.Save(investigation);db.Save(merge);db.Save(pm);return;
}
if(args is ["--pm-event-state",var eventState,var expectedKind,var expectedRead])
{
    using var db=new ConversationStore(eventState);
    var reports=db.Load().Single(c=>c.Board!=null).Messages.Where(m=>m.PmEventKey!=null).ToList();

    var report=reports.Single(m=>m.Kind==expectedKind);
    if(reports.Select(m=>m.PmEventKey).Distinct().Count()!=reports.Count ||
        report.PmUnread!=(expectedRead=="unread"))throw new InvalidOperationException("PM report identity or unread state differs");
    Console.WriteLine(report.PmEventKey);
    return;
}
if(args is ["--pm-fill-queue-fixture",var queueState])
{
    using var db=new ConversationStore(queueState);
    var pm=db.Load().Single(c=>c.Board!=null);
    foreach(var title in new[]{"first","second"})pm.Board!.Add(title,title,[],pm);
    db.Save(pm);
    return;
}
if(args is ["--pm-overdue-fixture",var state])
{
    using var db=new ConversationStore(state);
    var pm=db.Load().Single(c=>c.Board!=null);
    pm.Board!.Watch.Next=DateTimeOffset.Now.AddHours(-24);
    db.Save(pm);
    return;
}
if(args is ["--pm-report-fixture",var operation,var statePath])
{
    using var db=new ConversationStore(statePath);
    var pm=db.Load().Single(c=>c.Board!=null);
    var watch=pm.Board!.Watch;
    if(operation=="due")
    {
        var item=watch.Reports.Single();
        if(watch.Duties.Count!=0 || Math.Abs((item.Due-DateTimeOffset.Now).TotalMinutes-30)>1)throw new Exception("expected one report in 30 minutes");
        watch.Reports[0]=item with {Due=DateTimeOffset.Now.AddMinutes(-1)};
        watch.Events=false;watch.ChecksPerDay=0;watch.Next=null;db.Save(pm);
    }
    else if(watch.Reports.Count!=0 || pm.Messages.Count(m=>m.Kind=="일회성 진척 보고")!=1)throw new Exception("expected exactly one delivery");
    return;
}
if(args is ["--notification-cases"]){NotificationCases.Verify();Console.WriteLine("PASS notification and mention cases");return;}
if(args is ["--pm-signatures"]){PmApprovalSignatureCases.Verify(Path.GetFullPath("."));return;}
if(args is ["--completion-cases"]){await CompletionCases.Run([]);return;}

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
    if(args is ["--text-attachment"])
    {
        using var pasteStore=new ConversationStore(Path.Combine(root,"state"));
        await LeaderCases.VerifyAttachment(root,pasteStore);
        return;
    }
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
    PmApprovalSignatureCases.Verify(root);
    NotificationCases.Verify();
    CoordinatorReplyCases.Verify();
    TranscriptPresentationCases.Verify();
    MessageIndexCases.Verify();
    await WorkspaceCases.VerifyScopedEdit(root);
    await WorkspaceCases.VerifyConcurrentEdits(root);
    await QuotaCases.Verify(root);
    await CommitCases.Verify(root);
    HandoffCases.Verify(root);
    await LeaderCases.Verify(root);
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
