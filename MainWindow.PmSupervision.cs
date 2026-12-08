using System.Text.Json;
using LocalWorkbench.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LocalWorkbench;

public sealed partial class MainWindow
{
    private DispatcherQueueTimer? pmClock;
    private readonly HashSet<string> pmChecks=[];
    private readonly HashSet<string> pmManual=[];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ChatRun,HashSet<(string Worker,string Directory,string Kind,string? Scope)>> pmRedirects=new();

    private Conversation? ManagerOf(Conversation chat)=>chats.FirstOrDefault(c=>c.Board!=null &&
        StringComparer.OrdinalIgnoreCase.Equals(c.Project,chat.Project));
    private static long SessionVersion(Conversation c)=>c.Messages.LastOrDefault(m=>m.Author=="나")?.Time.UtcTicks??0;
    private static string ClipPm(string value,int length)=>value.Length<=length?value:value[..length]+"…";

    private void EnsurePmSchedule(Conversation pm)
    {
        var watch=pm.Board!.Watch;
        if(watch.ChecksPerDay!=0 && watch.Next==null){watch.Schedule(DateTimeOffset.Now);store.Save(pm);}
    }
    private void StartPmClock()
    {
        if(pmClock!=null)return;
        foreach(var pm in chats.Where(c=>c.Board!=null))
        {
            var watch=pm.Board!.Watch;
            foreach(var key in watch.Incidents.Where(p=>p.Value.Kind=="승인 대기").Select(p=>p.Key).ToArray())watch.Incidents.Remove(key);
            if(watch.Events)
                foreach(var chat in chats.Where(c=>c.Board==null && !c.Archived && StringComparer.OrdinalIgnoreCase.Equals(c.Project,pm.Project) && c.Status is ("실패" or "미해결")))
                    if(chat.Messages.LastOrDefault() is {} last && last.Time>=pm.CreatedAt && !watch.Incidents.ContainsKey(chat.Id))
                        watch.Incidents[chat.Id]=new(chat.Id,chat.Status,ClipPm(last.Text,1600),SessionVersion(chat));
            EnsurePmSchedule(pm);store.Save(pm);
        }
        pmClock=DispatcherQueue.CreateTimer();pmClock.Interval=TimeSpan.FromSeconds(3);
        pmClock.Tick+=(_,_)=>TickPm();pmClock.Start();TickPm();
    }
    private void ObservePm(Conversation child,string kind,string detail,string? permissionKey=null)
    {
        if(child.Board!=null)return;
        var pm=GetOrCreateManager(child.Project);
        var watch=pm.Board!.Watch;
        bool supervise=watch.Events || permissionKey!=null && watch.ApprovalRules.Any(r=>r.Enabled);
        if(permissionKey!=null && pendingPermissions.FirstOrDefault(p=>p.Key==permissionKey) is {} pending)
            ReportChild(pm,child,permissionKey,"승인 대기",pending.Request.Kind,!supervise || watch.SuspendedModel==pm.Coordinator.Id,true,request:pending.Request);
        if(!supervise)return;
        var key=permissionKey??child.Id;
        watch.Incidents[key]=new(child.Id,kind,ClipPm(detail,1600),SessionVersion(child));
        store.Save(pm);DrawPmBoard();
    }
    private static void AddPmDigest(PmWatch watch,string entry)
    {
        watch.Updates.Add(DateTimeOffset.Now.ToString("MM.dd HH:mm")+" · "+ClipPm(entry,450));
        if(watch.Updates.Count>50)watch.Updates.RemoveAt(0);
    }
    private void ClearPmApproval(Conversation chat,string key)
    {
        if(ManagerOf(chat) is {} pm && pm.Board!.Watch.Incidents.Remove(key)){store.Save(pm);DrawPmBoard();}
    }


    private void TickPm()
    {
        if(closing || exitRequested)return;
        foreach(var pm in chats.Where(c=>c.Board!=null && !c.Archived).ToArray())
        {
            var w=pm.Board!.Watch;
            if(pmChecks.Contains(pm.Id) || runs.ContainsKey(pm))continue;
            DeliverScheduledReports(pm);
            var manual=pmManual.Remove(pm.Id);
            if(!manual && w.SuspendedModel==pm.Coordinator.Id)continue;
            if(manual || w.Next<=DateTimeOffset.Now || w.Incidents.Values.Any(i=>i.Decision==null && (w.Events || i.Kind=="승인 대기" && w.ApprovalRules.Any(r=>r.Enabled))))
                _=InspectProject(pm,manual);
        }
    }

    private void DeliverScheduledReports(Conversation pm)
    {
        var reports=pm.Board!.Watch.Reports;
        var due=reports.Where(r=>r.Due<=DateTimeOffset.Now).OrderBy(r=>r.Due).ToArray();
        if(due.Length==0)return;
        var sessions=ProjectSessions(pm).ToDictionary(s=>s.Id);
        foreach(var report in due)
        {
            sessions.TryGetValue(report.SessionId,out var session);
            string text=report.Title+"\n"+(session==null?"대상 세션을 찾을 수 없습니다.":session.Title+" · "+session.Status);
            if(session?.Chat is {} child)
            {
                var latest=child.Messages.LastOrDefault(m=>m.Author!="나");
                if(latest!=null)text+=$"\n최근 기록 ({latest.Time:HH:mm}) · "+ClipPm(latest.Text,650);
                if(runs.GetValueOrDefault(child)?.Activity?.Detail is {Length:>0} detail)text+="\n현재 활동 · "+detail;
                int approvals=pendingPermissions.Count(p=>p.Chat==child && !p.Answer.Task.IsCompleted);
                if(approvals>0)text+=$"\n승인 대기 {approvals}건";
            }
            pm.Messages.Add(new("실행기","일회성 진척 보고",text){PmUnread=true,PmSessionIds=session?.Chat==null?null:[report.SessionId]});
            reports.Remove(report);
        }
        pm.UnreadResultTag??=NewResultTag();
        store.Save(pm);
        PmBadgeChanged?.Invoke();
        DrawList();if(current==pm)DrawCurrent();
    }

    private async Task InspectProject(Conversation pm,bool manual)
    {
        if(!pmChecks.Add(pm.Id))return;
        var board=pm.Board!;
        var w=board.Watch;
        var updates=w.Updates.ToArray();
        var model=pm.Coordinator;
        var settings=(w.Events,w.ChecksPerDay);
        var project=pm.Project;
        long pmVersion=SessionVersion(pm);
        bool periodic=w.Next<=DateTimeOffset.Now;
        var incidents=w.Incidents.Where(p=>p.Value.Decision==null && (w.Events || p.Value.Kind=="승인 대기" && w.ApprovalRules.Any(r=>r.Enabled))).ToDictionary();
        var approvalReview=ProjectApprovals(pm).Where(p=>incidents.ContainsKey(p.Key) && w.ApprovalRules.Any(r=>r.Enabled))
            .ToDictionary(p=>p.Key,p=>new{request=p.Request,rules=w.ApprovalRules.Where(r=>r.Applies(project,p.Request)).Select(r=>new{r.Id,r.Instruction}).ToArray()});
        var duties=w.Duties.Where(d=>!d.Paused).ToArray();
        var dutyVersions=duties.ToDictionary(d=>d.Id,d=>(d.Title,d.Condition));
        var revisions=chats.Where(c=>StringComparer.OrdinalIgnoreCase.Equals(c.Project,project)).ToDictionary(c=>c.Id,SessionVersion);
        try
        {
            DrawPmBoard();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(progressLifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var inspectionState=JsonSerializer.Serialize(ProjectSessions(pm).Where(s=>s.Chat!=pm)
                .OrderBy(s=>s.Id,StringComparer.Ordinal).Select(s=>new {s.Id,s.Status,run=s.Chat?.PmRunKey}));
            bool stateChanged=w.LastInspectionState!=null && w.LastInspectionState!=inspectionState;
            var snapshot=JsonSerializer.Serialize(new{
                reason=manual?"사용자 요청":periodic?"정기 점검":"세션 이벤트",
                previous=w.Report, previousCheck=w.Last, changes=updates, project,
                goals=pm.Messages.Where(m=>m.Author=="나").TakeLast(5).Select(m=>ClipPm(m.Text,600)),
                sessions=ProjectSessions(pm).Where(s=>s.Chat!=pm).Select(s=>new{s.Id,s.Title,s.Status,
                    latestUser=ClipPm(s.Chat?.Messages.LastOrDefault(m=>m.Author=="나")?.Text??"",400),
                    latestResult=ClipPm(s.Chat?.Messages.LastOrDefault()?.Text??"",450)}),
                incidents,approvalReview,duties=duties.Select(d=>new{d.Id,d.Title,d.Condition,d.LastResult,d.LastChecked}),
                assigned=board.Tasks.Where(t=>t.State!=PmState.Done).Select(t=>new{t.Title,t.DutyId,state=t.State.ToString()})});
            var result=await PmInspection.Run(store.DirectoryPath,pm,snapshot,ReadApiKey(),timeout.Token);
            if(closing || exitRequested || pm.Board!=board || pm.Project!=project)return;
            if(settings!=(w.Events,w.ChecksPerDay) || model!=pm.Coordinator || SessionVersion(pm)!=pmVersion || runs.ContainsKey(pm))
            {if(manual)pmManual.Add(pm.Id);return;}
            var decisions=(result.Incidents??[]).Where(x=>x!=null && !string.IsNullOrWhiteSpace(x.Key)).DistinctBy(x=>x.Key).ToDictionary(x=>x.Key);
            bool ask=false;
            bool currentEvent=false;
            bool addedDutyTask=false;
            var declinedRetries=new List<string>();
            var permissionReceipts=new List<string>();
            foreach(var (key,incident) in incidents)
            {
                if((!w.Events && !approvalReview.ContainsKey(key)) || !w.Incidents.TryGetValue(key,out var live) || !ReferenceEquals(live,incident))continue;
                var chat=chats.FirstOrDefault(c=>c.Id==incident.ChatId);
                if(chat==null || chat.Archived || chat.Project!=project){w.Incidents.Remove(key);continue;}
                if(SessionVersion(chat)!=incident.Version)
                {
                    if(pendingPermissions.Any(p=>p.Key==key && !p.Answer.Task.IsCompleted))
                        w.Incidents[key]=new(chat.Id,incident.Kind,incident.Detail,SessionVersion(chat));
                    else w.Incidents.Remove(key);
                    continue;
                }
                decisions.TryGetValue(key,out var decision);
                var permission=pendingPermissions.FirstOrDefault(p=>p.Key==key && !p.Answer.Task.IsCompleted);
                if(incident.Kind=="승인 대기" && permission==null){w.Incidents.Remove(key);continue;}
                currentEvent=true;
                var reason=decision?.Reason;
                var action=decision?.Action;
                incident.Decision=string.IsNullOrWhiteSpace(reason)?"세션 상태를 확인해 주세요.":reason;
                if(action=="redirect" && permission!=null && !string.IsNullOrWhiteSpace(reason))
                {
                    if(!runs.TryGetValue(chat,out var active) || active.Cancellation.IsCancellationRequested)continue;
                    var request=permission.Request;
                    var fingerprint=(request.Worker,request.Directory,request.Kind,PmApprovalRule.Signature(request));
                    var redirected=pmRedirects.GetOrCreateValue(active);
                    if(redirected.Contains(fingerprint))
                    {
                        incident.Decision="대안을 전달한 뒤 같은 범위의 권한 요청이 다시 들어왔습니다. 사용자 결정을 기다립니다.";
                        incident.Attention=true;ask=true;
                    }
                    else if(permission.Answer.TrySetResult(new(false,reason,FromProjectManager:true,DecisionModel:model)))
                    {
                        redirected.Add(fingerprint);
                        incident.Decision="원래 요청 거절 · 워커에 대안 전달 · "+reason;
                    }
                    else continue;
                }
                else if(permission!=null && approvalReview.TryGetValue(key,out var review))
                {
                    var rule=w.ApprovalRules.FirstOrDefault(r=>r.Id==decision?.RuleId && r.Applies(project,permission.Request));
                    if(action=="approve" && rule!=null && review.rules.Any(r=>r.Id==rule.Id) && !string.IsNullOrWhiteSpace(reason) &&
                        !permission.Answer.Task.IsCompleted && permission.Answer.TrySetResult(new(true,reason,FromProjectManager:true,DecisionModel:model)))
                    {
                        var req=permission.Request;
                        w.ApprovalHistory.Add(new(DateTimeOffset.Now,chat.Title,req.Kind,req.Directory,req.Scope,req.Details,rule.Instruction,reason));
                        incident.Decision="PM 자동 승인 · "+reason;
                        store.Save(pm);
                    }
                    else
                    {
                        incident.Attention=true;ask=true;
                        if(action!="ask" || string.IsNullOrWhiteSpace(reason))incident.Decision="활성 위임과 요청의 권한 범위를 확인할 수 없어 사용자 결정을 기다립니다.";
                    }
                }
                else if(permission!=null)
                {
                    if(action!="ask" || string.IsNullOrWhiteSpace(reason))incident.Decision="승인 요청이 처리되지 않았습니다. 사용자 결정을 기다립니다.";
                    incident.Attention=true;ask=true;
                }
                else if(action=="retry" && !string.IsNullOrWhiteSpace(reason) && TryPmRecovery(pm,chat,reason))
                    incident.Decision="복구 지시 · "+reason;
                else if(action!="note" || incident.Kind is ("중지됨" or "중단됨" or "실패" or "미해결"))
                {
                    if(action=="retry")
                    {
                        incident.Decision=chat.AutomaticRecoveryUsed?"이 사용자 요청의 자동 복구를 이미 사용했습니다.":"현재 세션 상태에서 복구 요청을 전달할 수 없습니다.";
                        declinedRetries.Add(chat.Title+" · 복구 미실행 · "+incident.Decision);
                    }
                    incident.Attention=true;
                    if(!w.Incidents.Values.Any(other=>other!=incident && other.Attention && other.Kind==incident.Kind && other.Detail==incident.Detail))ask=true;
                }
                if(incident.Kind!="완료" && (permission==null || !permission.Answer.Task.IsCompleted))
                    ReportChild(pm,chat,permission!=null?key:RunReportKey(chat),incident.Attention?"확인 필요":"PM 처리",
                        incident.Kind+" · "+incident.Decision,incident.Attention,permission!=null,model:!string.IsNullOrWhiteSpace(reason) && incident.Decision.Contains(reason,StringComparison.Ordinal)?model:null,role:"프로젝트 PM");
                if(permission!=null)permissionReceipts.Add(chat.Title+" · "+incident.Decision);
                AddPmDigest(w,chat.Title+" · "+incident.Kind+" · "+incident.Decision);
            }
            if(!manual && !periodic && !currentEvent){store.Save(pm);return;}
            foreach(var a in (result.Duties??[]).Where(x=>x!=null && !string.IsNullOrWhiteSpace(x.Id)).DistinctBy(x=>x.Id))
            {
                var duty=w.Duties.FirstOrDefault(d=>d.Id==a.Id && !d.Paused);
                if(duty==null || !dutyVersions.TryGetValue(a.Id,out var version) || version!=(duty.Title,duty.Condition))continue;
                if(chats.Any(c=>c.Project==project && c!=pm && SessionVersion(c)!=revisions.GetValueOrDefault(c.Id)))continue;
                duty.LastResult=a.Result??"";duty.LastChecked=DateTimeOffset.Now;
                bool ownCompletion=!manual && !periodic && incidents.Count>0 && incidents.Values.All(i=>
                    board.Tasks.Any(t=>t.Id==i.ChatId && t.DutyId==duty.Id));
                if(!ownCompletion && !string.IsNullOrWhiteSpace(a.Task) && board.Tasks.All(t=>t.DutyId!=duty.Id || t.State==PmState.Done))
                {
                    board.Add(duty.Title,a.Task,[],pm);
                    board.Tasks[^1].DutyId=duty.Id;
                    addedDutyTask=true;
                }
            }
            w.SuspendedModel=null;w.Last=DateTimeOffset.Now;
            var receipts=declinedRetries.Concat(permissionReceipts).ToArray();
            w.Report=receipts.Length==0?result.Summary:string.Join("\n",receipts);
            w.ReportSessionIds=PmReportTargets(pm,w.Report,(receipts.Length==0?result.SessionIds??[]:Array.Empty<string>())
                .Concat(incidents.Values.Select(i=>i.ChatId))).Select(c=>c.Id).ToArray();
            if(periodic || manual)foreach(var update in updates)w.Updates.Remove(update);
            if(periodic)w.Schedule(DateTimeOffset.Now);
            if(manual || periodic)w.LastInspectionState=inspectionState;
            if(manual || periodic && (stateChanged || addedDutyTask || currentEvent || updates.Length>0))RecordPmReport(pm,w.Report,ask && !currentEvent,w.ReportSessionIds);
            store.Save(pm);Pump(pm);
        }
        catch(Exception ex) when(!closing && !exitRequested)
        {
            if(pm.Board!=board || settings!=(w.Events,w.ChecksPerDay) || model!=pm.Coordinator || pm.Project!=project || SessionVersion(pm)!=pmVersion)return;
            if(ex is CreditExhaustedException)w.SuspendedModel=model.Id;
            w.Report="PM 점검 실패 · "+ex.Message;w.Last=DateTimeOffset.Now;
            if(periodic)w.Schedule(DateTimeOffset.Now);
            foreach(var (key,incident) in incidents)
                if(w.Incidents.TryGetValue(key,out var live) && ReferenceEquals(live,incident))
                {
                    live.Decision=w.Report;live.Attention=true;
                    if(chats.FirstOrDefault(c=>c.Id==live.ChatId) is {} child)
                        ReportChild(pm,child,live.Kind=="승인 대기"?key:RunReportKey(child),"확인 필요",live.Kind+" · "+w.Report,true,live.Kind=="승인 대기");
                }
            w.ReportSessionIds=incidents.Values.Select(i=>i.ChatId).Distinct().ToArray();
            if(incidents.Count==0)RecordPmReport(pm,w.Report,ex is CreditExhaustedException,w.ReportSessionIds,system:true);store.Save(pm);
        }
        catch(Exception) when(closing || exitRequested){}
        finally{pmChecks.Remove(pm.Id);if(!closing && !exitRequested){DrawList();if(current==pm)DrawCurrent();}}
    }

    private bool TryPmRecovery(Conversation pm,Conversation child,string instruction)
    {
        if(child.Status is not ("실패" or "미해결" or "중지됨" or "중단됨") || child.AutomaticRecoveryUsed || runs.ContainsKey(child) ||
            importingFiles.Contains(child) || child.Messages.LastOrDefault()?.Kind=="크레딧 소진")return false;
        var task=pm.Board!.Tasks.FirstOrDefault(t=>t.Id==child.Id);
        if(task!=null && task.State is not (PmState.NeedsAttention or PmState.Paused))return false;
        child.AutomaticRecoveryUsed=true;store.Save(child);
        if(task!=null){task.RecoveryVersion=SessionVersion(child);task.RecoveryInstruction=instruction;pm.Board.Resume(task);store.Save(pm);}
        else _=Send(scheduled:child,namedResume:true,recoveryInstruction:instruction);
        return true;
    }

    private void RecordPmReport(Conversation pm,string text,bool attention,string[]? sessions=null,bool system=false)
    {
        pm.Messages.Add(new(system?"실행기":pm.Coordinator.Name,attention?"PM 확인 필요":"PM 점검 보고",text){Model=system?null:pm.Coordinator,PmActorRole=system?null:"프로젝트 PM",PmSessionIds=sessions,PmUnread=true,PmAttention=attention});
        pm.UnreadResultTag??=NewResultTag();PmBadgeChanged?.Invoke();
        if(attention && !IsForeground)BackgroundResult?.Invoke(pm);
    }

    private bool DrawPmSupervision(Conversation pm)
    {
        var w=pm.Board!.Watch;
        if(pmPage==PmPage.Duties)
        {
            PmPanel.Children.Add(Text("상시 책임",18,true));
            foreach(var duty in w.Duties)
            {
                var item=new StackPanel{Spacing=5};
                item.Children.Add(Text(duty.Title+(duty.Paused?" · 일시중단":""),14,true));
                item.Children.Add(PmReferences(duty.Condition,pm,2));
                if(duty.LastChecked!=null)item.Children.Add(PmReferences($"최근 점검 {duty.LastChecked:MM.dd HH:mm} · {duty.LastResult}",pm,2));
                var full=new StackPanel{Spacing=6};full.Children.Add(PmReferences(duty.Condition,pm));
                if(!string.IsNullOrWhiteSpace(duty.LastResult))full.Children.Add(PmReferences(duty.LastResult,pm));
                item.Children.Add(new Expander{Header="지시와 점검 상세",Content=full});
                var actions=new StackPanel{Orientation=Orientation.Horizontal};
                actions.Children.Add(SmallButton("편집",async ()=>await EditPmDuty(pm,duty)));
                actions.Children.Add(SmallButton(duty.Paused?"재개":"일시중단",()=>{duty.Paused=!duty.Paused;store.Save(pm);DrawPmBoard();}));
                var menu=new MenuFlyout();
                var convert=new MenuFlyoutItem{Text="일회성 보고로 전환"};convert.Click+=async (_,_)=>await ConvertDutyToReport(pm,duty);menu.Items.Add(convert);
                var remove=new MenuFlyoutItem{Text="삭제"};remove.Click+=(_,_)=>{w.Duties.Remove(duty);store.Save(pm);DrawPmBoard();};menu.Items.Add(remove);
                var more=new Button{Content="⋯",Flyout=menu};Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more,"책임 관리");ToolTipService.SetToolTip(more,"책임 관리");actions.Children.Add(more);
                item.Children.Add(actions);PmPanel.Children.Add(PmRow(item));
            }
            PmPanel.Children.Add(SmallButton("상시 책임 추가",async ()=>await EditPmDuty(pm,null)));
            PmPanel.Children.Add(Text("승인 위임",16,true));
            var projectRule=w.ApprovalRules.FirstOrDefault(r=>r.IsProjectDefault && StringComparer.OrdinalIgnoreCase.Equals(r.Project,pm.Project));
            var delegated=new ToggleSwitch{Header="나 대신 승인",IsOn=projectRule?.Enabled==true,
                OnContent="PM이 판단",OffContent="사용자가 판단"};
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(delegated,"PmDelegateApprovals");
            delegated.Toggled+=(_,_)=>{
                if(delegated.IsOn)SavePmDelegation(pm,PmApprovalRule.ProjectDefaultInstruction,null,null,true);
                else if(w.ApprovalRules.FirstOrDefault(r=>r.IsProjectDefault && StringComparer.OrdinalIgnoreCase.Equals(r.Project,pm.Project)) is {} active)
                {
                    active.Enabled=false;store.Save(pm);
                    foreach(var item in ProjectApprovals(pm))ObservePm(item.Chat,"승인 대기",item.Request.Kind+" · "+item.Request.Details,item.Key);
                }
                DrawPmBoard();
            };
            PmPanel.Children.Add(delegated);
            PmPanel.Children.Add(Text("이 프로젝트의 세션에서 올라온 요청을 PM이 검토합니다. 영향이 크거나 범위를 확인할 수 없으면 물어봅니다. 별도로 등록한 위임은 각각 켜고 끌 수 있습니다.",12));
            foreach(var rule in w.ApprovalRules.Where(r=>!r.IsProjectDefault))
            {
                PmPanel.Children.Add(PmReferences(rule.Instruction,pm));
                var toggle=SmallButton(rule.Enabled?"위임 끄기":"위임 켜기",()=>{
                    rule.Enabled=!rule.Enabled;store.Save(pm);
                    foreach(var item in ProjectApprovals(pm))ObservePm(item.Chat,"승인 대기",item.Request.Kind+" · "+item.Request.Details,item.Key);
                    DrawPmBoard();
                });
                toggle.IsEnabled=StringComparer.OrdinalIgnoreCase.Equals(rule.Project,pm.Project);
                PmPanel.Children.Add(toggle);
            }
            if(w.ApprovalHistory.Count>0)
            {
                var logs=new StackPanel{Spacing=6};
                var history=new Expander{Header=$"자동 승인 기록 · {w.ApprovalHistory.Count}건",Content=logs};
                history.Expanding+=(_,_)=>{
                    logs.Children.Clear();
                    foreach(var log in w.ApprovalHistory.AsEnumerable().Reverse())
                        logs.Children.Add(PmReferences($"{log.Time:MM.dd HH:mm} · {log.Session} · {log.Kind}\n{log.Directory} · {log.Scope}\n{log.Request}\n위임 · {log.Rule}\n승인 이유 · {log.Reason}",pm));
                };
                PmPanel.Children.Add(history);
            }
            return true;
        }
        var header=new Grid{ColumnSpacing=8};
        header.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        header.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        header.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        header.Children.Add(Text("작업 보드",18,true));
        var schedule=new Button{Content=w.Next is {} next?$"다음 점검 {next:MM.dd HH:mm} ▾":"정기 점검 꺼짐 ▾"};
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(schedule,"PmSchedule");
        var options=new StackPanel{Spacing=6};
        var frequency=new ComboBox{Header="정기 점검",ItemsSource=new[]{"끔","하루 1회","하루 2회"},SelectedIndex=w.ChecksPerDay};
        frequency.SelectionChanged+=(_,_)=>{if(frequency.SelectedIndex<0 || w.ChecksPerDay==frequency.SelectedIndex)return;
            w.ChecksPerDay=frequency.SelectedIndex;w.Schedule(DateTimeOffset.Now);store.Save(pm);DrawPmBoard();};
        options.Children.Add(frequency);
        var events=new CheckBox{Content="세션 이벤트 점검",IsChecked=w.Events};
        events.Click+=(_,_)=>{w.Events=events.IsChecked==true;store.Save(pm);DrawPmBoard();};
        options.Children.Add(events);schedule.Flyout=new Flyout{Content=options};
        Grid.SetColumn(schedule,1);header.Children.Add(schedule);
        var inspect=SmallButton(pmChecks.Contains(pm.Id)?"점검 중":"지금 점검",()=>{pmManual.Add(pm.Id);TickPm();});
        inspect.IsEnabled=!pmChecks.Contains(pm.Id);Grid.SetColumn(inspect,2);header.Children.Add(inspect);
        PmPanel.Children.Add(header);
        if(w.Reports.Count>0)
        {
            PmPanel.Children.Add(Text($"예약 보고 · {w.Reports.Count}건",15,true));
            foreach(var report in w.Reports.OrderBy(r=>r.Due))
            {
                var target=ProjectSessions(pm).FirstOrDefault(s=>s.Id==report.SessionId);
                PmPanel.Children.Add(Text($"{report.Due:MM.dd HH:mm} · {report.Title} · {target?.Title??"대상 세션 없음"}"));
                PmPanel.Children.Add(SmallButton("예약 취소",()=>{w.Reports.Remove(report);store.Save(pm);DrawPmBoard();}));
            }
        }
        if(w.SuspendedModel==pm.Coordinator.Id)PmPanel.Children.Add(Text("API 크레딧 소진 · 충전 후 지금 점검을 누르세요.",12));
        if(w.Last!=null)
        {
            var body=new StackPanel{Spacing=4};body.Children.Add(PmReferences(w.Report,pm));
            bool attention=w.ReportSessionIds.Any(id=>w.Incidents.Values.Any(i=>i.ChatId==id && i.Attention));
            LinkPmReport(body,pm,w.Report,w.ReportSessionIds,attention);
            var report=new Expander{Header=$"최근 점검 {w.Last:MM.dd HH:mm} · 보고 보기",Content=body};
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(report,"PmLastReport");
            PmPanel.Children.Add(report);
        }
        return false;
    }

    private async Task ConvertDutyToReport(Conversation pm,PmDuty duty)
    {
        var targets=ProjectSessions(pm).Where(s=>s.Id!=pm.Id && s.Chat?.Archived!=true).ToArray();
        var target=new ComboBox{Header="보고할 세션",ItemsSource=targets.Select(s=>s.Title).ToArray(),SelectedIndex=targets.Length==1?0:-1};
        var minutes=new NumberBox{Header="몇 분 뒤에 보고할까요?",Value=30,Minimum=1,Maximum=int.MaxValue};
        var fields=new StackPanel{Spacing=8};fields.Children.Add(target);fields.Children.Add(minutes);
        var dialog=new ContentDialog{XamlRoot=Surface.XamlRoot,Title="상시 책임을 일회성 보고로 전환",Content=fields,
            PrimaryButtonText="전환",CloseButtonText="취소",IsPrimaryButtonEnabled=target.SelectedIndex>=0};
        target.SelectionChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=target.SelectedIndex>=0;
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary || target.SelectedIndex<0 ||
            !double.IsFinite(minutes.Value) || !pm.Board!.Watch.Duties.Remove(duty))return;
        pm.Board.Watch.Reports.Add(new(Guid.NewGuid().ToString("N"),duty.Title,targets[target.SelectedIndex].Id,DateTimeOffset.Now.AddMinutes(minutes.Value)));
        store.Save(pm);DrawPmBoard();
    }

    private async Task EditPmDuty(Conversation pm,PmDuty? duty)
    {
        var name=new TextBox{Header="상시 책임",Text=duty?.Title??"",PlaceholderText="이동 조작의 응답성 유지"};
        var condition=new TextBox{Header="다시 확인할 조건",Text=duty?.Condition??"",PlaceholderText="이동 처리 경로가 변경됐을 때",TextWrapping=TextWrapping.Wrap};
        var form=new StackPanel{Spacing=8};form.Children.Add(name);form.Children.Add(condition);
        var dialog=new ContentDialog{XamlRoot=Surface.XamlRoot,Title=duty==null?"상시 책임 추가":"상시 책임 편집",
            Content=form,PrimaryButtonText="저장",CloseButtonText="취소",IsPrimaryButtonEnabled=duty!=null};
        name.TextChanged+=Validate;condition.TextChanged+=Validate;
        void Validate(object s,TextChangedEventArgs e)=>dialog.IsPrimaryButtonEnabled=!string.IsNullOrWhiteSpace(name.Text)&&!string.IsNullOrWhiteSpace(condition.Text);
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
        if(duty==null){duty=new();pm.Board!.Watch.Duties.Add(duty);}
        duty.Title=name.Text.Trim();duty.Condition=condition.Text.Trim();store.Save(pm);DrawPmBoard();
    }
}
