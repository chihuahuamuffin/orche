using LocalWorkbench.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Documents;
using Windows.System;
using System.Text.RegularExpressions;

namespace LocalWorkbench;

public sealed partial class MainWindow
{
    private sealed record PendingPermission(Conversation Chat,WorkerPermission Request,FrameworkElement Card,FrameworkElement BoardCard,TextBlock DecisionNote,TaskCompletionSource<PermissionAnswer> Answer,string Key);
    private readonly List<PendingPermission> pendingPermissions=[];
    private PendingPermission[] ProjectApprovals(Conversation pm)=>pendingPermissions.Where(p=>
        !p.Answer.Task.IsCompleted && StringComparer.OrdinalIgnoreCase.Equals(p.Chat.Project,pm.Project)).ToArray();

    private string? DelegatePmApproval(Conversation pm,string typed)
    {
        var match=Regex.Match(typed.Trim(),@"^앞으로(?:는)?\s+(?<scope>[^\r\n?!]+?)\s+(?:알아서|자동(?:으로)?)\s*승인(?:해줘|해 줘|해주세요|해 주세요|해)[.!]?$");
        if(!match.Success)return null;
        var scope=match.Groups["scope"].Value.Trim();
        var pending=ProjectApprovals(pm);
        string? example=null;
        if(scope is "이런 건" or "이런건" or "이런 거" or "이런 것" or "이런 요청은" or "이런 경우는" or "이건" or "이 요청은" || scope.StartsWith("요청 ",StringComparison.Ordinal))
        {
            var candidates=scope.StartsWith("요청 ")?pending.Where(p=>p.Key==scope[3..].Trim()).ToArray():pending;
            if(candidates.Length!=1)return candidates.Length==0?
                "현재 참조할 승인 요청이 없습니다. ‘앞으로 프로젝트 안의 빌드 출력 쓰기는 알아서 승인해’처럼 권한과 범위를 적어 주세요.":
                "어느 요청과 같은 범위를 위임할지 지정해 주세요.\n"+string.Join("\n",candidates.Select(p=>
                    $"{p.Chat.Title} · {p.Request.Kind} · {ClipPm(p.Request.Details,160)}\n앞으로 요청 {p.Key} 알아서 승인해"));
            var req=candidates[0].Request;
            example=PmApprovalRule.Signature(req);
            if(example==null)return "이 요청은 권한 범위를 식별할 수 없어 개별 확인이 필요합니다.";
            scope=$"{req.Kind} · {req.Directory} · {req.Scope} · {PmApprovalRule.Describe(example)}";
        }
        SavePmDelegation(pm,scope,example,null);
        return "이 프로젝트에 승인 위임을 저장했습니다. PM이 요청별로 범위와 영향을 검토합니다. 상시 책임 → 승인 위임에서 해제할 수 있습니다.\n"+scope;
    }

    private void SavePmDelegation(Conversation pm,string scope,string? example,PmPerforceRead? perforce,bool projectDefault=false)
    {
        var watch=pm.Board!.Watch;
        var existing=watch.ApprovalRules.FirstOrDefault(r=>r.Project==pm.Project && r.Instruction==scope && r.Example==example && r.PerforceRead==perforce && r.IsProjectDefault==projectDefault);
        if(existing==null)watch.ApprovalRules.Add(new(Guid.NewGuid().ToString("N"),scope,pm.Project,example){PerforceRead=perforce,IsProjectDefault=projectDefault});
        else existing.Enabled=true;
        store.Save(pm);
        foreach(var item in ProjectApprovals(pm))ObservePm(item.Chat,"승인 대기",item.Request.Kind+" · "+item.Request.Details,item.Key);
    }

    private string ApproveAndDelegate(Conversation pm,PmCombinedApproval command)
    {
        var candidates=ProjectApprovals(pm).Where(p=>(command.RequestId==null || p.Key==command.RequestId)
            && (!command.Perforce || PmPerforceRead.From(p.Request)!=null)).ToArray();
        if(candidates.Length==0)return "현재 지시와 범위가 일치하는 승인 대기 요청이 없습니다.";
        if(candidates.Length>1)return "일치하는 요청이 여러 건입니다. 이번에 허용할 요청을 선택해 주세요.\n"+
            string.Join("\n",candidates.Select(p=>$"{p.Chat.Title} · 요청 {p.Key} {(command.Perforce?"퍼포스 조회 ":"")}허용하고 앞으로 자동 승인해"));
        var pending=candidates[0];
        var signature=PmApprovalRule.Signature(pending.Request);
        if(signature==null)return "요청의 권한 범위를 확인할 수 없어 위임하지 않았습니다. 요청 상세를 확인해 주세요.";
        var perforce=command.Perforce?PmPerforceRead.From(pending.Request):null;
        var scope=perforce==null?$"{pending.Request.Kind} · {pending.Request.Directory} · {PmApprovalRule.Describe(signature)}":
            $"읽기 전용 Perforce 조회 · {perforce.Server} · {perforce.User} · {perforce.Client} · {perforce.Directory}";
        if(!pending.Answer.TrySetResult(new(true)))return "해당 요청은 이미 처리되었거나 취소되었습니다.";
        SavePmDelegation(pm,scope,perforce==null?signature:null,perforce);
        return $"‘{pending.Chat.Title}’에 이번 승인 결정을 전달했습니다.\n이후 자동 승인 위임을 저장했습니다.\n{scope}";
    }

    private string? DecidePmApprovals(Conversation pm,string typed)
    {
        if(pm.Board==null)return null;
        if(PmCombinedApproval.Parse(typed) is {} combined)return ApproveAndDelegate(pm,combined);
        if(DelegatePmApproval(pm,typed) is {} delegation)return delegation;
        var match=Regex.Match(typed.Trim(),@"^(?:(?<all>전부|모두|전체)\s+|요청 (?<id>[0-9a-f]{32})\s+|(?<session>[^\r\n]+?) 세션(?:의 승인 요청을?)?\s+)?(?<action>승인|거절)(?:해(?:줘| 줘|주세요)?|해주세요)?[.!]?$");
        if(!match.Success)return null;
        bool approve=match.Groups["action"].Value=="승인";
        var pending=ProjectApprovals(pm);
        if(match.Groups["id"].Success)pending=pending.Where(p=>p.Key==match.Groups["id"].Value).ToArray();
        if(match.Groups["session"].Success)pending=pending.Where(p=>p.Chat.Title==match.Groups["session"].Value.Trim()).ToArray();
        if(pending.Length==0)return "이 지시에 해당하는 승인 대기 요청이 없습니다.";
        if(pending.Length>1 && !match.Groups["all"].Success)
            return "승인 대기가 여러 건입니다. 처리할 요청을 지정해 주세요.\n"+string.Join("\n",pending.Select(p=>
                $"{p.Chat.Title} · {p.Request.Kind} · {ClipPm(p.Request.Details,120)}\n요청 {p.Key} {match.Groups["action"].Value}해"));
        var answered=pending.Where(p=>p.Answer.TrySetResult(new(approve))).ToArray();
        if(answered.Length==0)return "해당 요청은 이미 처리되었거나 취소되었습니다.";
        return $"{match.Groups["action"].Value} 결정을 {answered.Length}건 전달했습니다.\n"+
            string.Join("\n",answered.Select(p=>$"{p.Chat.Title} · {p.Request.Kind} · {ClipPm(p.Request.Details,120)}"));
    }

    private async Task<PermissionAnswer> RequestApproval(Conversation chat,WorkerPermission request,CancellationToken ct)
    {
        var response=new TaskCompletionSource<PermissionAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop=ct.Register(()=>response.TrySetCanceled(ct));
        PendingPermission? pending=null;
        if(!DispatcherQueue.TryEnqueue(()=>{
            if(closing){response.TrySetResult(new(false));return;}
            if(response.Task.IsCompleted)return;
            var card=ApprovalCard(request,response);
            var boardCard=new StackPanel{Spacing=4};
            boardCard.Children.Add(SmallButton(chat.Title+" · 세션 보기",()=>OpenPmDetail(chat)));
            boardCard.Children.Add(ApprovalCard(request,response));
            var note=Text("",12);boardCard.Children.Add(note);
            pending=new(chat,request,card,boardCard,note,response,request.Id);pendingPermissions.Add(pending);
            ObservePm(chat,"승인 대기",request.Kind+" · "+request.Details,pending.Key);DrawApprovals();DrawList();
        }))return new(false);
        try{return await response.Task;}
        finally{DispatcherQueue.TryEnqueue(()=>{
            if(pending!=null)
            {
                pendingPermissions.Remove(pending);

            }
            if(!closing){DrawApprovals();DrawList();}
        });}
    }
    private void ReportPermissionDecision(Conversation chat,WorkerPermission request,PermissionAnswer? answer,ModelChoice leader)
    {
        DispatcherQueue.TryEnqueue(()=>{
            if(closing)return;
            var pm=GetOrCreateManager(chat.Project);
            var model=answer?.FromLeader==true?leader:answer?.DecisionModel;
            var role=answer?.FromLeader==true?"세션 리더":answer?.FromProjectManager==true?"프로젝트 PM":null;
            var kind=answer==null?"승인 요청 취소":answer.FromLeader?"대안으로 진행":
                answer.FromProjectManager?(answer.Approved?"PM 승인":"PM 대안 전달"):(answer.Approved?"승인":"거절");
            string detail=answer?.Description??"결정 전에 승인 대기가 종료되었습니다.";
            var source=chat.Messages.LastOrDefault(m=>m.PmSourceMessageKey==request.Id);
            ReportChild(pm,chat,request.Id,kind,detail,model:model,role:role,request:request,sourceMessageKey:request.Id,
                unread:source==null || !(source.SourceRead || SourceVisible(chat,source)));
            ClearPmApproval(chat,request.Id);
        });
    }

    private static FrameworkElement ApprovalCard(WorkerPermission request,TaskCompletionSource<PermissionAnswer> response)
    {
        var box=new StackPanel{Spacing=4};
        box.Children.Add(Text(request.Worker+" · "+request.Kind+" 승인 요청",14,true));
        box.Children.Add(Text(request.Directory+" · "+request.Scope,12));
        box.Children.Add(new ScrollViewer{MaxHeight=110,Content=Text(request.Details,12)});
        var feedback=new TextBox{PlaceholderText="거절 이유 (선택)"};box.Children.Add(feedback);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
        actions.Children.Add(SmallButton("승인",()=>response.TrySetResult(new(true))));
        actions.Children.Add(SmallButton("거절",()=>response.TrySetResult(new(false,feedback.Text))));
        box.Children.Add(actions);
        return box;
    }
    private void DrawApprovals()
    {
        var cards=pendingPermissions.Where(p=>p.Chat==current).Select(p=>p.Card).ToArray();
        if(Approvals.Children.SequenceEqual(cards))return;
        Approvals.Children.Clear();foreach(var card in cards)Approvals.Children.Add(card);
    }
    private void ToggleArchives(object sender,RoutedEventArgs e)
    {
        var next=chats.Where(c=>c.Archived==(ArchiveView.IsChecked==true)).OrderByDescending(Activity).FirstOrDefault();
        Switch(next);
    }
    private void TogglePinned(object sender,RoutedEventArgs e)
    {
        if(sender is FrameworkElement{Tag:Conversation c}){c.Pinned=!c.Pinned;store.Save(c);DrawList();}
    }
    private void ToggleArchived(object sender,RoutedEventArgs e)
    {
        if(sender is not FrameworkElement{Tag:Conversation c} || runs.ContainsKey(c) || c.Board!=null || FindPmTask(c)?.Task.State is not (null or PmState.Done))return;
        c.Archived=!c.Archived;store.Save(c);
        if(c==current)ToggleArchives(sender,e);else DrawList();
    }

    private sealed record MentionOption(string Label, ChatRecipient? Target=null,string? File=null)
    {
        public override string ToString()=>Label;
    }
    private IEnumerable<MentionOption> TargetOptions(Conversation source,string query)
    {
        var peers=chats.Where(c=>!c.Archived && StringComparer.OrdinalIgnoreCase.Equals(c.Project,source.Project)).ToArray();
        var pm=peers.FirstOrDefault(c=>c.Board!=null);
        IEnumerable<ChatRecipient> Targets()
        {
            yield return new("프로젝트 PM",pm?.Id??"", "프로젝트 PM");
            foreach(var chat in peers.Where(c=>c.Board==null))
            {
                yield return new("세션 리더",chat.Id,chat.Title);
                if(!runs.TryGetValue(chat,out var run))continue;
                foreach(var job in chat.Messages.SelectMany(m=>(m.Workers??[]).Concat(m.Run?.Attempts??[])).DistinctBy(j=>j.Id).Where(j=>run.Control.CanAddress(j.Id)))
                    yield return new("워커",chat.Id,job.Title,job.Id);
            }
        }
        foreach(var t in Targets())
        {
            string label=t.Role+" · "+(t.Role=="프로젝트 PM"?"프로젝트 전체":t.Title);
            if(t.WorkerId!=null)label+=" · "+peers.First(c=>c.Id==t.ChatId).Title;
            if(label.Contains(query,StringComparison.OrdinalIgnoreCase))yield return new(label,t);
        }
    }
    private readonly HashSet<string> sendingMentions=new();
    private async Task SendMention(Conversation source,ChatRecipient recipient)
    {
        string original=source.Draft;
        string prompt=original[recipient.Prefix.Length..].TrimStart();
        var files=source.DraftFiles.ToArray();
        if(string.IsNullOrWhiteSpace(prompt) && files.Length==0){Notify("대상에게 전달할 내용을 입력해 주세요.");return;}
        var target=chats.FirstOrDefault(c=>c.Id==recipient.ChatId && !c.Archived && StringComparer.OrdinalIgnoreCase.Equals(c.Project,source.Project));
        if(target==null){Notify("이 대상은 현재 호출할 수 없습니다.");return;}
        if(!sendingMentions.Add(source.Id))return;
        try
        {
            if(runs.TryGetValue(target,out var run) && run.Cancellation.IsCancellationRequested){Notify("대상 세션이 중지 중입니다.");return;}
            if(recipient.WorkerId is {} id)
            {
                if(run==null || !await run.Control.AddressWorker(id,prompt,files,run.Cancellation.Token))
                {Notify("워커가 지시를 받지 못했습니다. 입력을 유지합니다.");return;}
                target.Messages.Add(new("나","워커 직접 지시",prompt,Files:files){Recipient=recipient});
                store.Save(target);
            }
            if(source!=target)source.Messages.Add(new("나","다른 세션에 보낸 지시",prompt,Files:files){Recipient=recipient});
            if(source.Draft==original){source.Draft="";source.DraftRecipient=null;}
            source.DraftFiles.RemoveAll(f=>files.Contains(f));store.Save(source);
            if(current==source)
            {
                painting=true;Composer.Text=source.Draft;painting=false;
                HideMentions();DrawCurrent();Controls();
            }
            if(recipient.WorkerId==null)
                _=Send(scheduled:target,userInstruction:prompt,userFiles:files,recipient:recipient);
            else if(target==current)DrawCurrent();
        }
        catch(Exception ex){Notify("멘션 전달 중 오류 · "+ex.Message);}
        finally{sendingMentions.Remove(source.Id);}
    }
    private CancellationTokenSource? mentionLookup;
    private int mentionStart,mentionEnd;
    private void HideMentions()
    {
        mentionLookup?.Cancel();FileMentions.Visibility=Visibility.Collapsed;FileMentions.ItemsSource=null;
    }
    private async void QueueMentions()
    {
        HideMentions();
        var chat=current;if(chat==null || closing)return;
        var lookup=new CancellationTokenSource();mentionLookup=lookup;
        try
        {
            await Task.Delay(160,lookup.Token);
            string text=Composer.Text;int caret=Composer.SelectionStart;
            string before=text[..caret];
            var match=Regex.Match(before,@"(?:^|\s)@(?<term>[^\s@]*)$");
            if(!match.Success && chat.DraftRecipient==null)
                match=Regex.Match(before,@"^@(?<term>[^@\r\n]+)$");
            if(!match.Success)return;
            var term=match.Groups["term"];
            var targets=term.Index==1?TargetOptions(chat,term.Value).ToArray():[];
            mentionStart=term.Index-1;mentionEnd=caret;
            if(targets.Length>0){FileMentions.ItemsSource=targets;FileMentions.SelectedIndex=-1;FileMentions.Visibility=Visibility.Visible;}
            var files=await ProjectFiles.Find(chat.Project,term.Value,lookup.Token);
            if(lookup.IsCancellationRequested || current!=chat || Composer.Text!=text || Composer.SelectionStart!=caret)return;
            var selected=FileMentions.SelectedItem;
            var options=targets.Concat(files.Select(f=>new MentionOption(term.Index==1?"파일 · "+f:f,File:f))).ToArray();
            FileMentions.ItemsSource=options;FileMentions.SelectedItem=selected;FileMentions.Visibility=ToVisibility(options.Length>0);
        }
        catch(OperationCanceledException){}
        catch(IOException){}
        catch(UnauthorizedAccessException){}
        finally{if(mentionLookup==lookup)mentionLookup=null;lookup.Dispose();}
    }
    private void InsertMention(MentionOption? picked=null)
    {
        var option=picked??FileMentions.SelectedItem as MentionOption;
        if(option==null || Composer.SelectionStart!=mentionEnd){HideMentions();return;}
        var text=Composer.Text;
        if(mentionStart<0 || mentionEnd>text.Length || text[mentionStart]!='@'){HideMentions();return;}
        var target=option.Target;
        if(target is {Role:"프로젝트 PM",ChatId:""} && current!=null)target=target with {ChatId=GetOrCreateManager(current.Project).Id};
        string reference=target==null?"`"+option.File+"` ":target.Prefix+" ";
        if(target!=null && current!=null)current.DraftRecipient=target;
        Composer.Text=text[..mentionStart]+reference+text[mentionEnd..];
        Composer.SelectionStart=mentionStart+reference.Length;HideMentions();Composer.Focus(FocusState.Programmatic);
    }
    private void PickMention(object sender,ItemClickEventArgs e)=>InsertMention(e.ClickedItem as MentionOption);
    private bool MentionKey(KeyRoutedEventArgs e)
    {
        if(FileMentions.Visibility!=Visibility.Visible)return false;
        switch(e.Key)
        {
            case VirtualKey.Escape:HideMentions();break;
            case VirtualKey.Down:FileMentions.SelectedIndex=Math.Min(FileMentions.SelectedIndex+1,FileMentions.Items.Count-1);FileMentions.ScrollIntoView(FileMentions.SelectedItem);break;
            case VirtualKey.Up:FileMentions.SelectedIndex=Math.Max(0,FileMentions.SelectedIndex-1);FileMentions.ScrollIntoView(FileMentions.SelectedItem);break;
            case VirtualKey.Enter when FileMentions.SelectedIndex>=0:case VirtualKey.Tab when FileMentions.SelectedIndex>=0:InsertMention();break;
            default:return false;
        }
        e.Handled=true;return true;
    }

    private sealed record MatchHit(ChatLine Message,int Offset,string Label){public override string ToString()=>Label;}
    private async void FindInChat()
    {
        var chat=current;if(chat==null)return;
        var query=new TextBox{PlaceholderText="현재 대화와 워커 보고에서 찾기"};
        var results=new ListBox{MaxHeight=360};var panel=new StackPanel{Spacing=8,MinWidth=300};panel.Children.Add(query);panel.Children.Add(results);
        var dialog=new ContentDialog{Title="대화 본문 검색",Content=panel,XamlRoot=Surface.XamlRoot,CloseButtonText="닫기",PrimaryButtonText="이동",IsPrimaryButtonEnabled=false};
        void Search()
        {
            var hits=new List<MatchHit>();string term=query.Text;
            if(term.Length>0)foreach(var line in chat.Messages)
            {
                for(int from=0;from<line.Text.Length;)
                {
                    int at=line.Text.IndexOf(term,from,StringComparison.OrdinalIgnoreCase);if(at<0)break;
                    int start=Math.Max(0,at-20);var excerpt=line.Text[start..Math.Min(line.Text.Length,at+term.Length+48)].ReplaceLineEndings(" ");
                    hits.Add(new(line,at,line.Author+" · "+excerpt));from=at+term.Length;
                }
            }
            results.ItemsSource=hits;results.SelectedIndex=hits.Count>0?0:-1;dialog.IsPrimaryButtonEnabled=hits.Count>0;
        }
        query.TextChanged+=(_,_)=>Search();
        query.KeyDown+=(_,e)=>{if(e.Key==VirtualKey.Enter && results.Items.Count>0){int n=results.Items.Count;results.SelectedIndex=(results.SelectedIndex+(KeyDown(VirtualKey.Shift)?n-1:1))%n;results.ScrollIntoView(results.SelectedItem);e.Handled=true;}};
        bool chosen=false;results.DoubleTapped+=(_,_)=>{chosen=true;dialog.Hide();};dialog.Opened+=(_,_)=>query.Focus(FocusState.Programmatic);
        var decision=await dialog.ShowAsync();
        if(current!=chat || (!chosen && decision!=ContentDialogResult.Primary) || results.SelectedItem is not MatchHit hit)return;
        var owner=chat.Messages.Take(chat.Messages.IndexOf(hit.Message)+1).LastOrDefault(m=>m.IsRequest);
        if(owner==null)return;
        // The full source text also covers markdown, folded worker reports and repeated occurrences.
        ShowDetail(0,owner,hit.Message);
        var full=new TextBox{Text=hit.Message.Text,IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,MaxHeight=400};
        full.Loaded+=(_,_)=>{full.Focus(FocusState.Programmatic);full.Select(hit.Offset,query.Text.Length);};
        Details.Children.Insert(0,full);
    }

    private async void ViewWorkingDiff(object sender,RoutedEventArgs e)
    {
        if(sender is not FrameworkElement{Tag:string project})return;
        using var lifetime=new CancellationTokenSource();
        try
        {
            var files=await ProjectFiles.Changed(project,lifetime.Token);
            var picker=new ComboBox{ItemsSource=files,HorizontalAlignment=HorizontalAlignment.Stretch,Header="현재 변경 파일"};
            var body=new ContentControl();var panel=new StackPanel{Spacing=8,MinWidth=320};
            panel.Children.Add(picker);panel.Children.Add(body);
            var dialog=new ContentDialog{Title="로컬 커밋 대상 diff",Content=panel,XamlRoot=Surface.XamlRoot,CloseButtonText="닫기"};
            picker.SelectionChanged+=async (_,_)=>{
                if(picker.SelectedItem is not string path)return;
                body.Content=null;
                try{var patch=await ProjectFiles.Diff(project,path,lifetime.Token);
                    if(!lifetime.IsCancellationRequested && Equals(picker.SelectedItem,path))body.Content=patch.Length>0?PatchView(path,patch,project,dialog.Hide):Text("현재 파일 내용은 HEAD와 같습니다.");}
                catch(OperationCanceledException){}
                catch(Exception ex){if(Equals(picker.SelectedItem,path))body.Content=Text(ex.Message);}
            };
            picker.SelectedIndex=files.Length>0?0:-1;if(files.Length==0)body.Content=Text("커밋할 변경이 없습니다.");
            await dialog.ShowAsync();
        }catch(Exception ex){Notify(ex.Message);}finally{lifetime.Cancel();}
    }
}
