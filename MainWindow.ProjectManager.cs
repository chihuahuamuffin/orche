using LocalWorkbench.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Windows.ApplicationModel.DataTransfer;

namespace LocalWorkbench;

public sealed partial class MainWindow
{
    private void OpenProjectManager(object sender,RoutedEventArgs args)
    {
        if(sender is not FrameworkElement {Tag:string project})return;
        var manager=GetOrCreateManager(project);
        ArchiveView.IsChecked=false;SearchBox.Text="";Switch(manager);
    }

    private Conversation GetOrCreateManager(string project)
    {
        var manager=chats.FirstOrDefault(c=>c.Board!=null && StringComparer.OrdinalIgnoreCase.Equals(c.Project,project));
        if(manager==null)
        {
            manager=new(){Project=project,Title="프로젝트 PM",TitleManuallySet=true,Board=new()};
            chats.Insert(0,manager);store.Save(manager);
        }
        EnsurePmSchedule(manager);
        return manager;
    }

    private (Conversation Manager,PmTask Task)? FindPmTask(Conversation c)
    {
        foreach(var manager in chats.Where(x=>x.Board!=null))
            if(manager.Board!.Tasks.FirstOrDefault(t=>t.Id==c.Id) is {} task)return (manager,task);
        return null;
    }

    private sealed record ProjectSession(string Id,string Title,string Status,Conversation? Chat,PmTask? Task,Conversation? Owner);

    private IEnumerable<ProjectSession> ProjectSessions(Conversation source)
    {
        var project=chats.Where(c=>StringComparer.OrdinalIgnoreCase.Equals(c.Project,source.Project)).ToArray();
        var manager=project.FirstOrDefault(c=>c.Board!=null);
        var tasks=manager?.Board?.Tasks.ToDictionary(t=>t.Id)??new();
        foreach(var c in project)
        {
            tasks.Remove(c.Id,out var task);
            yield return new(c.Id,c.Title,c.Archived?"보관됨":c.Status,c,task,manager);
        }
        foreach(var task in tasks.Values)
            yield return new(task.Id,task.Title,task.State.ToString(),null,task,manager);
    }

    private string ResumeProjectSession(Conversation source,string query,string? instruction=null,bool byUser=true)
    {
        var names=ProjectSessions(source).ToArray();
        query=query.Trim();
        var matches=names.Where(s=>s.Title.Equals(query,StringComparison.OrdinalIgnoreCase) || s.Id==query).ToArray();
        if(matches.Length==0 && query.Length>0)matches=names.Where(s=>s.Title.Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(matches.Length==0)return $"‘{query}’에 해당하는 세션을 이 프로젝트에서 찾지 못했습니다. 사이드바의 제목을 확인해 주세요.";
        if(matches.Length>1)return "후보가 여러 개입니다. 원하는 항목의 ID를 복사해 ‘ID 세션 재개해줘’로 지정해 주세요.\n"+
            string.Join("\n",matches.Select(s=>$"• {s.Title} · {s.Status} · {s.Id}"));
        var target=matches[0];
        if(target.Chat?.Archived==true)return $"‘{target.Title}’은 보관된 대화입니다. 먼저 복원해 주세요.";
        if(target.Chat==source)return $"‘{target.Title}’은 현재 대화입니다. 이 대화에 이어갈 작업을 입력해 주세요.";
        if(closing || exitRequested)return "Orche 종료 중입니다.";
        if(target.Chat!=null && importingFiles.Contains(target.Chat))return $"‘{target.Title}’에 첨부 파일을 가져오는 중입니다. 잠시 후 다시 시도해 주세요.";
        if(target.Chat!=null && runs.TryGetValue(target.Chat,out var live))
            return live.Cancellation.IsCancellationRequested?$"‘{target.Title}’은 중단 처리 중입니다.":$"‘{target.Title}’은 이미 실행 중입니다.";
        if(target.Task is {} task && target.Owner is {} owner)
        {
            if(task.State==PmState.Queued)return $"‘{target.Title}’은 이미 대기열에 있습니다.";
            if(task.State is not (PmState.Paused or PmState.NeedsAttention or PmState.Done))return $"‘{target.Title}’의 현재 상태는 {target.Status}입니다.";
            ResumePmTaskByUser(owner,task,instruction,byUser);
            return task.State==PmState.Queued?$"기존 세션 ‘{target.Title}’을 재개 대기열에 넣었습니다.":$"기존 세션 ‘{target.Title}’을 재개했습니다.";
        }
        if(target.Chat is not {} child || !child.Messages.Any(m=>m.IsRequest))return $"‘{target.Title}’에 재개할 작업 기록이 없습니다.";
        child.AutomaticRecoveryUsed=false;store.Save(child);
        _=Send(scheduled:child,namedResume:true,recoveryInstruction:instruction,userResume:byUser);
        return $"기존 세션 ‘{target.Title}’을 재개했습니다.";
    }

    private void ResumePmTaskByUser(Conversation owner,PmTask task,string? instruction=null,bool byUser=true)
    {
        var child=chats.FirstOrDefault(c=>c.Id==task.Id);
        if(!string.IsNullOrWhiteSpace(instruction))
        {
            task.RecoveryVersion=child==null?0:SessionVersion(child);
            task.RecoveryInstruction=instruction;
        }
        if(child!=null)
        {
            child.AutomaticRecoveryUsed=false;
            store.Save(child);
        }
        owner.Board!.Resume(task);
        if(byUser && child!=null)QueueResumeReply(owner,task,child);
        store.Save(owner);Pump(owner);
    }

    private static bool IsStoppedSession(Conversation child)=>child.Status is "중지됨" or "중단됨" or "실패" or "미해결";

    private static string? StoppedReport(Conversation pm,Conversation child)
    {
        if(!IsStoppedSession(child) || child.PmRunKey==null)return null;
        return pm.Messages.LastOrDefault(m=>m.PmEventKey==child.PmRunKey)?.PmEventKey;
    }

    private void QueueResumeReply(Conversation pm,PmTask task,Conversation child)
    {
        if(StoppedReport(pm,child) is not {} parent)return;
        task.ResumeReplyTo=parent;
        if(pm.Board!.Next()==task)return;
        ReportChild(pm,child,parent+"/resume","재개 대기","사용자가 재개를 요청했습니다. 실행 순서를 기다립니다.",replyTo:parent,unread:false);
    }

    private void EndResumeWait(Conversation pm,PmTask task,string detail,bool unread=true)
    {
        if(task.ResumeReplyTo is not {} parent)return;
        task.ResumeReplyTo=null;
        if(chats.FirstOrDefault(c=>c.Id==task.Id) is {} child)
            ReportChild(pm,child,parent+"/resume","재개 보류",detail,replyTo:parent,unread:unread);
    }

    private string ProjectOverview(Conversation pm)
    {
        var sessions=chats.Where(c=>c!=pm && !c.Archived && StringComparer.OrdinalIgnoreCase.Equals(c.Project,pm.Project));
        return System.Text.Json.JsonSerializer.Serialize(new {
            supervision=pm.Board?.Watch is {} w ? new {w.Events,w.ChecksPerDay,w.Next,w.Last,w.Report,w.Reports,w.Duties,w.Incidents,w.Updates,
                approvalRules=w.ApprovalRules.Select(r=>new{r.Instruction,r.Enabled}),recentApprovals=w.ApprovalHistory.TakeLast(5).Select(a=>new{a.Session,a.Kind,a.Time,a.Reason})}:null,
            pendingApprovals=pm.Board==null?null:ProjectApprovals(pm).Select(p=>new{requestId=p.Key,session=p.Chat.Title,p.Request.Kind,p.Request.Details}),
            directory=ProjectSessions(pm).Select(s=>new{s.Id,s.Title,s.Status,current=s.Id==pm.Id}),
            queue=pm.Board?.Tasks.Where(t=>t.State!=PmState.Done).Select(t=>new{t.Title,status=t.State.ToString()}),
            sessions=(pm.Board==null?Enumerable.Empty<Conversation>():sessions).OrderByDescending(Activity).Take(30).Select(c=>new{c.Title,c.Status,
                latest=c.Messages.LastOrDefault(m=>m.Author!="나")?.Text is string s?s[..Math.Min(350,s.Length)]:""})
        });
    }

    private void RecoverPmBoards()
    {
        foreach(var manager in chats.Where(c=>c.Board!=null).ToArray())
        {
            foreach(var task in manager.Board!.Tasks.Where(t=>t.State is PmState.Running or PmState.Pausing))
            {
                var chat=chats.FirstOrDefault(c=>c.Id==task.Id);
                if(chat!=null && runs.ContainsKey(chat))continue;
                task.State=chat?.Status switch {"완료"=>PmState.Done,"실패" or "미해결"=>PmState.NeedsAttention,_=>PmState.Paused};
            }
            foreach(var report in manager.Messages.Where(m=>m.PmApprovalPending).ToArray())
                if(report.PmEventKey is {} key && !pendingPermissions.Any(p=>p.Key==key) &&
                    chats.FirstOrDefault(c=>c.Id==report.PmSessionIds?.FirstOrDefault()) is {} owner)
                    ReportChild(manager,owner,key,"승인 요청 종료","앱 재시작으로 이전 승인 요청이 종료됐습니다.");
            foreach(var paused in manager.Board.Tasks.Where(t=>t.State==PmState.Paused))
            {
                var child=chats.FirstOrDefault(c=>c.Id==paused.Id);
                if(child?.Status is not ("중지됨" or "중단됨") || manager.Messages.Any(m=>m.PmEventKey==RunReportKey(child)))continue;
                var source=child.Messages.LastOrDefault();
                ReportChild(manager,child,RunReportKey(child),"작업 중단",source?.Text??"저장된 세션이 중단 상태입니다.",
                    unread:source?.SourceRead!=true,sourceMessageKey:source?.NavigationKey);
            }
            store.Save(manager);Pump(manager);
        }
        DrawPmBoard();
    }

    private void Pump(Conversation manager)
    {
        while(!closing && !exitRequested && manager.Board!.Next() is {} task)
        {
            var child=chats.FirstOrDefault(c=>c.Id==task.Id);
            if(child==null)
            {
                child=new(){Id=task.Id,Title=task.Title,TitleManuallySet=true,Project=manager.Project,
                    Coordinator=task.Coordinator,Worker=task.Worker,UseProviderWorkerDefault=task.ProviderDefault,AllowFileEdits=task.AllowEdits};
                chats.Insert(0,child);store.Save(child);
            }
            if(task.UserInstruction==null && task.RecoveryInstruction!=null && SessionVersion(child)!=task.RecoveryVersion)
            {
                task.RecoveryInstruction=null;task.State=PmState.NeedsAttention;EndResumeWait(manager,task,"대기 중 세션이 변경되어 재개를 보류했습니다.");store.Save(manager);continue;
            }
            var userInstruction=task.UserInstruction;
            var userFiles=task.UserFiles;
            var recipient=task.UserRecipient;task.UserRecipient=null;
            task.UserInstruction=null;task.UserFiles=[];
            task.State=PmState.Running;store.Save(manager);
            _=Send(scheduled:child,assignment:task,userInstruction:userInstruction,userFiles:userFiles,recipient:recipient);
        }
        foreach(var waiting in manager.Board!.Queue().Where(t=>!t.WaitedForSlot))
        {
            waiting.WaitedForSlot=true;store.Save(manager);
        }
        if(!closing)DrawList();
    }

    internal (bool Unread,int Mentions) TaskbarAttention()=>Conversation.UnreadAttention(chats);
    internal event Action? PmBadgeChanged;
    internal event Action<Conversation,ChatLine>? PmAttentionNeeded;

    private void ReportChild(Conversation pm,Conversation child,string key,string kind,string detail,bool attention=false,bool pendingApproval=false,string? replyTo=null,ModelChoice? model=null,string? role=null,WorkerPermission? request=null,bool unread=true,string? sourceMessageKey=null)
    {
        int index=pm.Messages.FindLastIndex(m=>m.PmEventKey==key);
        var previous=index<0?null:pm.Messages[index];
        request??=previous?.PmOriginalRequest;
        string text=child.Title+" · "+(request!=null && model!=null?detail:ClipPm(detail,450));
        if(previous?.Text==text && previous.Kind==kind && previous.PmAttention==attention && previous.PmApprovalPending==pendingApproval && previous.Model==model && previous.PmActorRole==role && previous.PmOriginalRequest==request)return;
        var line=new ChatLine(model?.Name??"실행기",kind,text){Model=model,ApprovalReason=request!=null && role!=null?detail:null,PmActorRole=role,PmOriginalRequest=request,PmSessionIds=[child.Id],PmSourceTitle=child.Title,
            Recipient=request?.WorkerId is {} workerId && role!=null?new("워커",child.Id,request.Worker,workerId):null,
            Time=previous?.Time??DateTimeOffset.Now,PmEventKey=key,PmReplyTo=replyTo,PmSourceMessageKey=sourceMessageKey,PmUnread=unread,PmAttention=attention,PmApprovalPending=pendingApproval,
            ReportUpdatedAt=previous!=null?DateTimeOffset.Now:null};
        if(index<0)pm.Messages.Add(line);else pm.Messages[index]=line;
        if(unread)pm.UnreadResultTag??=NewResultTag();
        else if(!pm.Messages.Any(m=>m.PmUnread))pm.UnreadResultTag=null;
        store.Save(pm);PmBadgeChanged?.Invoke();
        if(current==pm)DrawCurrent();
        if(unread && attention && previous?.PmAttention!=true && !IsForeground && !exitRequested)PmAttentionNeeded?.Invoke(pm,line);
    }

    private static string RunReportKey(Conversation chat)=>chat.PmRunKey??=chat.Id+"/"+SessionVersion(chat);

    private void FinishPmTask(Conversation chat,bool userStopped=false)
    {
        if(chat.Board==null && chat.Messages.LastOrDefault() is {} result)
        {
            var pm=GetOrCreateManager(chat.Project);
            var watch=pm.Board!.Watch;
            string kind=result.Kind=="크레딧 소진"?result.Kind:chat.Status switch {
                "완료"=>"작업 완료","실패" or "미해결"=>chat.Status,
                "중지됨" or "중단됨"=>userStopped?"사용자 중지":"작업 중단",_=>""};
            if(exitRequested && kind=="작업 중단")kind="앱 종료로 중단";
            if(kind.Length>0)
            {
                bool needsDecision=kind!="앱 종료로 중단" && kind is not ("작업 완료" or "사용자 중지") &&
                    (!watch.Events || watch.SuspendedModel==pm.Coordinator.Id || kind=="크레딧 소진");
                string detail=kind=="작업 완료"?ResultNotification.Format(chat,ReportText.ToPlainSummary(result.Text)).Body:result.Text;
                bool unseen=!userStopped && !result.SourceRead && !SourceVisible(chat,result);
                if(unseen){result.PmUnread=true;chat.UnreadResultTag??=NewResultTag();store.Save(chat);}
                ReportChild(pm,chat,RunReportKey(chat),kind,detail,needsDecision,unread:unseen,sourceMessageKey:result.NavigationKey);
            }
        }
        if(FindPmTask(chat) is {} item && item.Task.State is PmState.Running or PmState.Pausing)
        {
            item.Task.State=chat.Messages.LastOrDefault()?.Kind=="크레딧 소진"?PmState.NeedsAttention:
                chat.Status switch {"완료"=>PmState.Done,"중지됨" or "중단됨"=>PmState.Paused,_=>PmState.NeedsAttention};
            if(item.Task.State==PmState.Done)item.Task.FinishedAt=DateTimeOffset.Now;
            store.Save(item.Manager);
            if(!exitRequested)DispatcherQueue.TryEnqueue(()=>Pump(item.Manager));
        }
        if(!exitRequested && chat.Board==null)
        {
            if(chat.Status is "실패" or "미해결" || (!userStopped && chat.Status is ("중지됨" or "중단됨")) || chat.Messages.LastOrDefault()?.Kind=="크레딧 소진")
                ObservePm(chat,chat.Status,chat.Messages.LastOrDefault()?.Text??chat.Status);
            else if(chat.Status=="완료" && chat.AutomaticRecoveryUsed && ManagerOf(chat) is {} recovered)
            {
                var watch=recovered.Board!.Watch;watch.Incidents.Remove(chat.Id);
                AddPmDigest(watch,chat.Title+" · 복구 완료 · "+chat.Messages.LastOrDefault()?.Text);store.Save(recovered);
            }
            else if(chat.Status=="완료" && ManagerOf(chat)?.Board?.Watch is {} w &&
                (w.Duties.Any(d=>!d.Paused) || w.Incidents.Values.Any(i=>i.Attention)))
                ObservePm(chat,"완료",chat.Messages.LastOrDefault()?.Text??"");
        }
        if(chat.Board!=null && !exitRequested)DispatcherQueue.TryEnqueue(()=>Pump(chat));
    }

    private void PausePmTask(Conversation manager,PmTask task)
    {
        if(task.State==PmState.Queued){task.State=PmState.Paused;task.WaitedForSlot=false;EndResumeWait(manager,task,"사용자가 재개 대기를 중지했습니다.",false);}
        else if(task.State==PmState.Running && chats.FirstOrDefault(c=>c.Id==task.Id) is {} child && runs.TryGetValue(child,out var run))
        {
            task.State=PmState.Pausing;
            store.Save(manager);run.UserStopped=true;run.Stop();
        }
        store.Save(manager);DrawPmBoard();
    }

    private enum PmPage { Chat, Board, Duties }
    private PmPage pmPage;
    private Conversation? pmDetailSession;
    private void PmHeaderResized(object sender,SizeChangedEventArgs args)
    {
        bool wrap=args.NewSize.Width<510;
        Grid.SetRow(PmTabs,wrap?1:0);
        Grid.SetColumn(PmTabs,wrap?0:3);
        Grid.SetColumnSpan(PmTabs,wrap?4:1);
    }

    private void SelectPmTab(object sender,RoutedEventArgs args)
    {
        pmPage=ReferenceEquals(sender,PmBoardTab)?PmPage.Board:ReferenceEquals(sender,PmDutiesTab)?PmPage.Duties:PmPage.Chat;
        pmDetailSession=null;detailsOpen=false;LayoutPanels();DrawPmBoard();if(pmPage==PmPage.Chat)QueueTranscriptScroll();
    }

    private void OpenPmDetail(Conversation child)
    {
        pmDetailSession=child;detailsOpen=true;reviewNav=true;LayoutPanels();DrawPmSessionDetail(child);
    }

    private void DrawPmSessionDetail(Conversation child)
    {
        PmSessionPanel.Children.Clear();
        PmSessionPanel.Children.Add(SmallButton("상세 닫기",()=>{pmDetailSession=null;detailsOpen=false;LayoutPanels();}));
        PmSessionPanel.Children.Add(Text(child.Title,18,true));
        PmSessionPanel.Children.Add(Text(child.Status,13));
        if(child.Messages.LastOrDefault(m=>m.Author!="나") is {} result)
            PmSessionPanel.Children.Add(PmReferences(result.Text,current!));
        foreach(var issue in current!.Board!.Watch.Incidents.Values.Where(i=>i.ChatId==child.Id && i.Attention))
            PmSessionPanel.Children.Add(PmReferences("확인 필요 · "+(issue.Decision??issue.Detail),current!));
        PmSessionPanel.Children.Add(SmallButton("전체 세션 열기",()=>Switch(child)));
    }

    private Border PmRow(UIElement content)=>new(){
        Child=content,Padding=new Thickness(4,10,4,12),BorderThickness=new Thickness(0,0,0,1),
        BorderBrush=(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["StudioLine"]};

    private List<Conversation> PmReportTargets(Conversation pm,string report,IEnumerable<string> ids)
    {
        var sessions=chats.Where(c=>c!=pm && c.Project.Equals(pm.Project,StringComparison.OrdinalIgnoreCase)).ToArray();
        var targets=new List<Conversation>();
        void Add(Conversation? child){if(child!=null && !targets.Contains(child))targets.Add(child);}
        foreach(var id in ids)Add(sessions.FirstOrDefault(c=>c.Id==id));
        // Older reports identify sessions by quoted title, sometimes followed by their ID.
        var quotes=new[]{("'","'"),("‘","’"),("“","”"),("\"","\""),("`","`"),("「","」")};
        foreach(var group in sessions.GroupBy(c=>c.Title,StringComparer.Ordinal))
        {
            foreach(var child in group)
                if(report.Contains(child.Id,StringComparison.OrdinalIgnoreCase))Add(child);
            if(group.Count()==1 && group.Key.Length>0 && quotes.Any(q=>report.Contains(q.Item1+group.Key+q.Item2,StringComparison.Ordinal)))
                Add(group.First());
        }
        return targets;
    }

    private void LinkPmReport(Panel panel,Conversation pm,string report,string[] ids,bool attention,string? sourceTitle=null,IEnumerable<TextBlock>? prose=null)
    {
        var sessions=chats.Where(c=>c.Board==null && StringComparer.OrdinalIgnoreCase.Equals(c.Project,pm.Project)).ToArray();
        var names=new Dictionary<string,Conversation>(StringComparer.Ordinal);
        foreach(var group in sessions.Where(c=>!string.IsNullOrWhiteSpace(c.Title)).GroupBy(c=>c.Title))
        {
            var candidates=group.Where(c=>ids.Contains(c.Id)).ToArray();
            if(candidates.Length==1)names[group.Key]=candidates[0];
            else if(!group.Skip(1).Any())names[group.Key]=group.First();
        }
        if(!string.IsNullOrEmpty(sourceTitle) && ids.Length==1 && sessions.FirstOrDefault(c=>c.Id==ids[0]) is {} source)
            names[sourceTitle]=source;

        var linked=new HashSet<string>();
        foreach(var block in prose??panel.Children.OfType<TextBlock>())
        foreach(var run in block.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().ToArray())
        {
            var value=run.Text;
            int start=0,position=block.Inlines.IndexOf(run);
            while(start<value.Length)
            {
                var match=names.Where(p=>!linked.Contains(p.Value.Id))
                    .Select(p=>(Title:p.Key,Chat:p.Value,Index:value.IndexOf(p.Key,start,StringComparison.Ordinal)))
                    .Where(m=>m.Index>=0).OrderBy(m=>m.Index).ThenByDescending(m=>m.Title.Length).FirstOrDefault();
                if(match.Chat==null)break;
                Microsoft.UI.Xaml.Documents.Run Slice(string text)=>new(){Text=text,FontFamily=run.FontFamily,
                    FontSize=run.FontSize,FontWeight=run.FontWeight,FontStyle=run.FontStyle};
                if(match.Index>start)block.Inlines.Insert(position++,Slice(value[start..match.Index]));
                var link=new Microsoft.UI.Xaml.Documents.Hyperlink();
                link.Inlines.Add(Slice(match.Title));link.Click+=(_,_)=>Switch(match.Chat);
                AutomationProperties.SetName(link,match.Title+" 세션 열기");
                block.Inlines.Insert(position++,link);linked.Add(match.Chat.Id);
                start=match.Index+match.Title.Length;
            }
            if(start>0)run.Text=value[start..];
        }
        if(attention)
            AddPmReportLinks(panel,PmReportTargets(pm,report,ids).Where(c=>!linked.Contains(c.Id) && !report.Contains(c.Title,StringComparison.Ordinal)));
    }

    private void AddPmReportLinks(Panel panel,IEnumerable<Conversation> targets)
    {
        foreach(var child in targets)
        {
            var label=new TextBlock{Text=child.Title+"  ↗",FontSize=13,TextWrapping=TextWrapping.Wrap,IsHitTestVisible=false};
            var link=new HyperlinkButton{Content=label,Padding=new Thickness(6,4,6,4),HorizontalAlignment=HorizontalAlignment.Left};
            link.Click+=(_,_)=>Switch(child);
            AutomationProperties.SetName(link,child.Title+" 세션 열기");
            ToolTipService.SetToolTip(link,"세션 열기 · "+child.Id);
            panel.Children.Add(link);
        }
    }

    private Button PmSessionLink(Conversation child,string caption)
    {
        var button=SmallButton(caption,()=>Switch(child));
        var title=Text(caption,14,true);
        title.IsTextSelectionEnabled=false;
        title.IsHitTestVisible=false;
        button.Content=title;
        button.MaxWidth=double.PositiveInfinity;
        button.HorizontalAlignment=HorizontalAlignment.Left;
        button.Padding=new Thickness(0);
        button.Foreground=(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["StudioAccent"];
        ToolTipService.SetToolTip(button,"세션 열기 · "+child.Id);
        var menu=new MenuFlyout();
        var copy=new MenuFlyoutItem{Text="세션 ID 복사"};
        copy.Click+=(_,_)=>{var data=new DataPackage();data.SetText(child.Id);Clipboard.SetContent(data);};
        menu.Items.Add(copy);button.ContextFlyout=menu;
        AutomationProperties.SetName(button,caption==child.Title?child.Title+" 세션 보기":caption);
        return button;
    }

    private TextBlock PmReferences(string? source,Conversation pm,int lines=0)
    {
        var text=Text("",13);
        text.MaxLines=lines;
        text.TextTrimming=TextTrimming.CharacterEllipsis;
        var value=source??"";
        var pattern="""(?<id>\b[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\b|\b[0-9a-fA-F]{32}\b)|`(?<path>[A-Za-z]:[\\/][^`\r\n]+)`|(?<path>(?:file:///[A-Za-z]:/|[A-Za-z]:[\\/])[^\s)`"'<>|]+)""";
        int start=0;
        foreach(System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(value,pattern))
        {
            if(match.Index>start)text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run{Text=value[start..match.Index]});
            var id=match.Groups["id"].Value;
            var raw=id.Length>0?id:match.Groups["path"].Value;
            var child=id.Length>0?chats.FirstOrDefault(c=>c.Id.Equals(id,StringComparison.OrdinalIgnoreCase) && c.Project==pm.Project):null;
            Uri? uri=null;
            if(id.Length==0)Uri.TryCreate(raw,UriKind.Absolute,out uri);
            var label=id.Length>0?child?.Title??"ID":Path.GetFileName(Path.TrimEndingDirectorySeparator(uri?.IsFile==true?uri.LocalPath:raw));
            var link=new Microsoft.UI.Xaml.Documents.Hyperlink();
            link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run{Text=string.IsNullOrEmpty(label)?"폴더":label});
            ToolTipService.SetToolTip(link,raw);
            link.Click+=(_,_)=>{if(child!=null)Switch(child);else if(uri?.IsFile==true)OpenReportLink(uri);else {var data=new DataPackage();data.SetText(raw);Clipboard.SetContent(data);Notify("ID를 복사했습니다.");}};
            text.Inlines.Add(link);start=match.Index+match.Length;
        }
        if(start<value.Length)text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run{Text=value[start..]});
        return text;
    }

    private string? pmViewKey;
    private void DrawPmBoard()
    {
        var manager=current;
        bool isPm=manager?.Board!=null;
        bool chat=!isPm || pmPage==PmPage.Chat;
        PmTabs.Visibility=ToVisibility(isPm);
        ChatBody.Visibility=ComposerArea.Visibility=ToVisibility(chat);
        PmScroll.Visibility=ToVisibility(!chat);
        var approvals=isPm?ProjectApprovals(manager!):[];
        foreach(var item in approvals)
        {
            var reason=manager!.Board!.Watch.Incidents.GetValueOrDefault(item.Key)?.Decision;
            item.DecisionNote.Text=reason??"";
            item.DecisionNote.Visibility=ToVisibility(!string.IsNullOrWhiteSpace(reason));
        }
        var cards=pmPage==PmPage.Board?approvals.Select(p=>p.BoardCard).ToArray():[];
        PmApprovalSection.Visibility=ToVisibility(cards.Length>0);
        if(!PmApprovalCards.Children.SequenceEqual(cards))
        {
            foreach(var stale in PmApprovalCards.Children.Except(cards).ToArray())PmApprovalCards.Children.Remove(stale);
            foreach(var card in cards)if(!PmApprovalCards.Children.Contains(card))PmApprovalCards.Children.Add(card);
            PmApprovalTitle.Text=$"승인 대기 · {cards.Length}건";
        }
        if(manager?.Board is not {} board){pmViewKey=null;return;}
        PmChatTab.IsChecked=chat;PmBoardTab.IsChecked=pmPage==PmPage.Board;PmDutiesTab.IsChecked=pmPage==PmPage.Duties;
        int count=board.Tasks.Where(t=>t.State==PmState.NeedsAttention).Select(t=>t.Id)
            .Concat(approvals.Select(p=>p.Chat.Id)).Concat(board.Watch.Incidents.Values.Where(i=>i.Attention).Select(i=>i.ChatId)).Distinct().Count();
        PmBoardTab.Content=count==0?"작업 보드":$"작업 보드  {count}";
        AutomationProperties.SetName(PmBoardTab,count==0?"작업 보드":$"작업 보드 · 확인 필요 {count}개 세션");
        if(pmDetailSession is {} childDetail)DrawPmSessionDetail(childDetail);
        if(chat){pmViewKey=null;return;}
        var sessions=chats.ToDictionary(c=>c.Id);
        string Detail(PmTask t)=>sessions.TryGetValue(t.Id,out var c)?runs.GetValueOrDefault(c)?.Activity?.Detail??c.Status:"";
        var key=System.Text.Json.JsonSerializer.Serialize(new{manager.Coordinator,manager.Id,pmPage,checking=pmChecks.Contains(manager.Id),watch=new{board.Watch.Events,board.Watch.ChecksPerDay,board.Watch.Last,board.Watch.Next,board.Watch.Report,board.Watch.SuspendedModel,
            board.Watch.ReportSessionIds,board.Watch.Reports,board.Watch.Duties,board.Watch.Incidents,board.Watch.ApprovalRules,historyCount=board.Watch.ApprovalHistory.Count},rows=board.Tasks.Select(t=>new{t.Id,t.State,detail=Detail(t)})});
        if(key==pmViewKey)return;
        pmViewKey=key;PmPanel.Children.Clear();
        if(DrawPmSupervision(manager))return;
        var queue=board.Queue().ToList();
        var incidents=board.Watch.Incidents.Values.Where(i=>i.Kind!="승인 대기" && (i.Attention || i.Decision==null))
            .GroupBy(i=>i.ChatId).ToDictionary(g=>g.Key,g=>g.Last());
        var standalone=incidents.Keys.Where(id=>sessions.ContainsKey(id) && !board.Tasks.Any(t=>t.Id==id)).ToArray();
        void Incident(StackPanel panel,PmIncident issue)
        {
            var raw=issue.Decision??issue.Detail;
            bool checkError=raw.StartsWith("PM 점검 실패") || raw.Contains("BytePositionInLine");
            bool quota=raw.Contains("한도") && (raw.Contains("초과") || raw.Contains("소진"));
            if(quota){panel.Children.Add(Text("한도 대기",13,true));
                var retry=System.Text.RegularExpressions.Regex.Match(raw,@"20\d{2}[-./년]\s*\d{1,2}[-./월]\s*\d{1,2}일?\s+(?:오전 |오후 )?\d{1,2}(?::|시\s*)\d{2}");
                if(retry.Success)panel.Children.Add(Text("재시도 가능 시각 · "+retry.Value,12));}
            if(checkError)
            {
                panel.Children.Add(Text("PM 점검 응답을 읽지 못했습니다. 최신 상태를 다시 확인하세요.",13));
                panel.Children.Add(new Expander{Header="오류 상세",Content=PmReferences(raw,manager)});
                panel.Children.Add(SmallButton("다시 점검",()=>{pmManual.Add(manager.Id);TickPm();}));
                return;
            }
            var body=PmReferences(raw,manager,2);
            bool expanded=false;
            var chevron=new FontIcon{Glyph="\uE70D",FontSize=11};
            var caption=new TextBlock{Text="더 보기",FontSize=12};
            var content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,VerticalAlignment=VerticalAlignment.Center};
            content.Children.Add(chevron);content.Children.Add(caption);
            var toggle=new Button{Content=content,Padding=new Thickness(7,2,8,2),HorizontalAlignment=HorizontalAlignment.Left};
            AutomationProperties.SetName(toggle,"더 보기");
            toggle.Click+=(_,_)=>{
                expanded=!expanded;
                caption.Text=expanded?"접기":"더 보기";
                chevron.Glyph=expanded?"\uE70E":"\uE70D";
                AutomationProperties.SetName(toggle,caption.Text);
                body.MaxLines=expanded?0:2;
            };
            toggle.Visibility=Visibility.Collapsed;
            body.IsTextTrimmedChanged+=(_,_)=>toggle.Visibility=ToVisibility(expanded || body.IsTextTrimmed);
            panel.Children.Add(body);
            panel.Children.Add(toggle);
        }
        void Move(PmTask t,PmTask dest){board.Move(t,dest);store.Save(manager);DrawPmBoard();}
        void Group(string title,IEnumerable<PmTask> group,bool always=false)
        {
            var tasks=group.ToList();
            int total=tasks.Count+(title=="확인 필요"?standalone.Length:0);
            if(!always && total==0)return;
            var list=PmPanel;
            if(title=="최근 완료"){list=new StackPanel();PmPanel.Children.Add(new Expander{Header=$"{title}  {total}",Content=list,HorizontalAlignment=HorizontalAlignment.Stretch});}
            else PmPanel.Children.Add(Text($"{title}  {total}",14,true));
            if(title=="확인 필요")foreach(var id in standalone)
            {
                var item=new StackPanel{Spacing=5};item.Children.Add(PmSessionLink(sessions[id],sessions[id].Title));Incident(item,incidents[id]);list.Children.Add(PmRow(item));
            }
            foreach(var t in tasks)
            {
                var row=new Grid{ColumnSpacing=8,RowSpacing=4};
                row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
                row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
                row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
                row.RowDefinitions.Add(new(){Height=GridLength.Auto});
                row.RowDefinitions.Add(new(){Height=GridLength.Auto});
                var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=4,VerticalAlignment=VerticalAlignment.Center};
                Grid.SetColumn(actions,2);row.Children.Add(actions);
                string caption=(t.State==PmState.Queued?$"{queue.IndexOf(t)+1}. ":"")+t.Title;
                bool hasSession=sessions.TryGetValue(t.Id,out var target);
                FrameworkElement heading=hasSession?PmSessionLink(target!,caption):Text(caption);
                heading.VerticalAlignment=VerticalAlignment.Center;
                Grid.SetColumn(heading,1);row.Children.Add(heading);
                string state=t.State switch{
                    PmState.NeedsAttention=>target?.Status=="실패"?"실패":"미해결",PmState.Paused=>"중지됨",
                    PmState.Running=>"진행 중",PmState.Pausing=>"중단 중",PmState.Queued=>"대기",_=>"완료"};
                var badge=new Border{Child=new TextBlock{Text=state,FontSize=12},Padding=new Thickness(7,2,7,2),
                    CornerRadius=new CornerRadius(5),VerticalAlignment=VerticalAlignment.Center,
                    Background=(Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["StudioBubble"]};
                row.Children.Add(badge);
                var body=new StackPanel{Spacing=6};
                if(incidents.TryGetValue(t.Id,out var issue))Incident(body,issue);
                if(t.State==PmState.Running && Detail(t) is {Length:>0} detail && detail!=state)body.Children.Add(PmReferences(detail,manager,1));
                if(body.Children.Count>0){Grid.SetRow(body,1);Grid.SetColumnSpan(body,3);row.Children.Add(body);}
                void Button(string name,Action click,bool enabled=true)
                {
                    var button=new Button{Content=name,IsEnabled=enabled,FontSize=13,Padding=new Thickness(9,3,9,3)};
                    button.Click+=(_,_)=>click();
                    AutomationProperties.SetName(button,t.Title+" "+name);
                    actions.Children.Add(button);
                }
                if(t.State==PmState.Queued)
                {
                    int i=queue.IndexOf(t);
                    Button("↑",()=>Move(t,queue[i-1]),i>0);Button("↓",()=>Move(t,queue[i+1]),i+1<queue.Count);
                    row.CanDrag=true;row.AllowDrop=true;
                    row.DragStarting+=(_,e)=>{e.Data.Properties["OrchePmTask"]=t.Id;e.AllowedOperations=DataPackageOperation.Move;};
                    row.DragOver+=(_,e)=>{if(e.DataView.Properties.ContainsKey("OrchePmTask")){e.AcceptedOperation=DataPackageOperation.Move;e.Handled=true;}};
                    row.Drop+=(_,e)=>{if(e.DataView.Properties.TryGetValue("OrchePmTask",out var id) && queue.Find(q=>q.Id==id as string) is {} from)Move(from,t);e.Handled=true;};
                }
                if(t.State is PmState.Running or PmState.Queued)Button("일시중단",()=>PausePmTask(manager,t));
                if(t.State==PmState.Pausing)Button("중단 중",()=>{},false);
                if(t.State is PmState.Paused or PmState.NeedsAttention)Button("재개",()=>ResumePmTaskByUser(manager,t));
                list.Children.Add(PmRow(row));
            }
        }
        Group("확인 필요",board.Tasks.Where(t=>t.State==PmState.NeedsAttention));
        if(!board.Tasks.Any(t=>t.State is PmState.Running or PmState.Pausing) && queue.Count==0){var empty=new StackPanel{Orientation=Orientation.Horizontal,Spacing=16};empty.Children.Add(Text("진행 중  0",13));empty.Children.Add(Text("대기열  0",13));PmPanel.Children.Add(empty);}
        else {
        Group("진행 중",board.Tasks.Where(t=>t.State is PmState.Running or PmState.Pausing),true);
        Group("대기열",queue,true);
        }
        Group("일시중단",board.Tasks.Where(t=>t.State==PmState.Paused));
        Group("최근 완료",board.Tasks.Where(t=>t.State==PmState.Done).OrderByDescending(t=>t.FinishedAt).Take(5));
        PmPanel.Children.Add(SmallButton("대기열에 작업 추가",async ()=>await AddPmTask(manager)));
    }

    private async Task AddPmTask(Conversation manager)
    {
        var input=new TextBox{PlaceholderText="작업 목표와 완료 조건",AcceptsReturn=true,TextWrapping=TextWrapping.Wrap};
        var dialog=new ContentDialog{XamlRoot=Surface.XamlRoot,Title="대기열에 작업 추가",Content=input,
            PrimaryButtonText="추가",CloseButtonText="취소",IsPrimaryButtonEnabled=false};
        input.TextChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=!string.IsNullOrWhiteSpace(input.Text);
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
        string prompt=input.Text.Trim();
        var firstLine=prompt.Split('\n')[0].Trim();
        manager.Board!.Add(firstLine[..Math.Min(60,firstLine.Length)],prompt,[],manager);
        store.Save(manager);Pump(manager);
    }
}
