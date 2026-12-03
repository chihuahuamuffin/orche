using LocalWorkbench.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace LocalWorkbench;

public sealed partial class MainWindow
{
    private sealed record RequestItem(ChatLine Request,string Label)
    {
        public override string ToString()=>Label;
    }
    private bool smallNav,reviewNav;
    private bool followTranscriptEnd=true,transcriptScrollQueued;
    private double lastTranscriptOffset;
    private const double EndTolerance=2;
    private readonly HashSet<ChatLine> openWorkLogs=new(ReferenceEqualityComparer.Instance);

    private void LayoutPanels()
    {
        if(!ready)return;
        double width=WorkspaceGrid.ActualWidth;
        if(width<=0)width=1240;
        double scale=Surface.XamlRoot?.RasterizationScale??1;
        CaptionInset.Width=new(Math.Max(0,AppWindow.TitleBar.RightInset/scale));
        bool narrow=width<780;
        bool nav=detailsOpen?reviewNav && width>=1020:narrow?smallNav:sidebarOpen;
        Sidebar.Visibility=SidebarGrip.Visibility=ToVisibility(nav);
        LeftCol.Width=new(nav?ConstrainSidebar(preferredSidebarWidth??(width<740?160:196),width):44);
        Grid.SetColumn(QuotaRefresh,nav?1:0);
        Grid.SetRow(QuotaRefresh,nav?0:2);
        LocalStorageNote.Visibility=ToVisibility(nav);
        bool stacked=detailsOpen && narrow;
        Grid.SetRow(DetailsArea,stacked?1:0);
        Grid.SetColumn(DetailsArea,stacked?0:2);
        Grid.SetColumnSpan(DetailsArea,stacked?3:1);
        DetailsArea.BorderThickness=stacked?new(0,1,0,0):new(1,0,0,0);
        BottomDetail.Height=new(stacked?Math.Min(440,WorkspaceGrid.ActualHeight*.43):0);
        RightCol.Width=new(detailsOpen && !stacked?Math.Min(640,(width-LeftCol.Width.Value)*.46):0);
        DetailsArea.Visibility=ToVisibility(detailsOpen);
        DetailsButton.Content=detailsOpen?"상세 닫기":"작업 상세";
        UpdateModelButton(ComposeTools.ActualWidth);
    }
    private void UpdateModelButton(double available)
    {
        if(available<=0)available=700;
        bool stacked=available<600;
        Grid.SetColumnSpan(ModelQuotaHint,stacked?3:1);
        Grid.SetColumn(WritePermission,stacked?0:1);
        Grid.SetRow(WritePermission,stacked?1:0);
        Grid.SetRow(ComposeActions,stacked?1:0);
        RouteLabel.MaxWidth=Math.Max(45,available-(stacked?38:240));
        DrawQuota();
    }
    private void ToolbarSizeChanged(object sender,SizeChangedEventArgs e)
    {if(ready)UpdateModelButton(e.NewSize.Width);}
    private void ToggleSidebar(object sender,RoutedEventArgs e)=>ToggleSidebar();
    private void ToggleSidebar()
    {
        bool opening=Sidebar.Visibility!=Visibility.Visible;
        if(detailsOpen && WorkspaceGrid.ActualWidth>=1020)reviewNav=opening;
        else
        {
            if(WorkspaceGrid.ActualWidth<780)smallNav=opening;else sidebarOpen=opening;
            if(opening)detailsOpen=false;
        }
        LayoutPanels();
    }
    private void ToggleDetails(object sender,RoutedEventArgs e)=>ToggleDetails();
    private void ToggleDetails()
    {
        detailsOpen=!detailsOpen;reviewNav=false;LayoutPanels();if(detailsOpen)DrawDetails();
    }
    private void DetailTab(SelectorBar sender,SelectorBarSelectionChangedEventArgs e)
    {
        if(ready && int.TryParse(sender.SelectedItem?.Tag?.ToString(),out var index) && index!=detailMode)
        {detailMode=index;DrawDetails();}
    }
    private void ShowDetail(int mode,ChatLine? request,ChatLine? worker=null)
    {
        followLatest=false;inspectedRequest=request;selectedWorker=worker;
        if(!detailsOpen)reviewNav=false;
        detailMode=mode;detailsOpen=true;LayoutPanels();DrawDetails();
    }
    private void TurnChanged(object sender,SelectionChangedEventArgs e)
    {
        if(populatingTurns || TurnPicker.SelectedItem is not RequestItem turn)return;
        followLatest=false;inspectedRequest=turn.Request;selectedWorker=null;DrawDetails();
    }
    private IReadOnlyList<ChatLine> ForRequest(ChatLine? request)
    {
        if(current==null || request==null)return [];
        int index=current.Messages.FindIndex(m=>ReferenceEquals(m,request));
        if(index<0)return [];
        return current.Messages.Skip(index+1).TakeWhile(m=>!m.IsRequest).ToArray();
    }
    private static string Clip(string text,int max)=>text.Length<=max?text:text[..max].TrimEnd()+"…";
    private static int PreviewLength(string text)
    {
        int end=Math.Min(text.Length,360),lines=1;
        for(int i=0;i<end;i++)
            if(text[i]=='\n' && ++lines>4){end=i;break;}
        if(end==text.Length)return end;
        if(end>0 && char.IsHighSurrogate(text[end-1]))end--;
        return text.AsSpan(0,end).TrimEnd().Length;
    }
    private static List<ReviewCheck> LatestChecks(IEnumerable<ChatLine> reports)=>
        ReviewCheck.Latest(reports);
    private static List<ChatLine> ReviewsSinceLastEdit(IReadOnlyList<ChatLine> turn)=>
        turn.Reverse().TakeWhile(m=>!m.IsEditAssignment).Where(m=>m.IsReviewReport).Reverse().ToList();
    private static string CheckLabel(IReadOnlyList<ChatLine> reviews)
    {
        if(reviews.LastOrDefault()?.Checks is {Length:>0})
        {
            var checks=LatestChecks(reviews);
            return $"검증 {checks.Count(c=>c.Status=="pass")}/{checks.Count} 통과";
        }
        return $"검증 보고 {reviews.Count}건";
    }
    private void UpdateProjectHeading()
    {
        ProjectName.Text=current==null?App.DisplayName:PName(current.Project);
        ChatTitle.Text=current?.Title??"프로젝트 열기";
        Title=current==null?App.DisplayName:ProjectName.Text+" / "+ChatTitle.Text+" · "+App.DisplayName;
        ToolTipService.SetToolTip(ProjectName,current?.Project);
        ToolTipService.SetToolTip(ComposerProject,current?.Project);
        ComposerProject.Visibility=ToVisibility(current!=null);
        ToolTipService.SetToolTip(ChatTitle,ChatTitle.Text);
    }
    private void DrawCurrent()
    {
        UpdateProjectHeading();
        UpdateModelButton(ComposeTools.ActualWidth);
        bool empty=current==null || current.Messages.Count==0;
        Welcome.Visibility=ToVisibility(empty);WelcomeOpen.Visibility=ToVisibility(current==null);
        WelcomeTitle.Text=current==null?"어느 프로젝트에서 작업할까요?":"어떤 작업을 맡길까요?";
        WelcomeHint.Text=current==null?"작업할 로컬 폴더를 선택하세요.":"증상이나 원하는 결과를 적고, 필요한 캡처를 붙여넣으세요.";
        ChatStatus.Text=current?.Status??"";ChatStatus.Visibility=ToVisibility(!empty);
        DetailsButton.IsEnabled=!empty;
        messageAnchors.Clear();Transcript.Children.Clear();DraftAttachments.Children.Clear();
        if(current!=null)
        {
            DrawTranscript(current.Messages);
            foreach(var file in current.DraftFiles)DraftAttachments.Children.Add(SmallButton(file.Name,()=>Preview(file,true)));
        }
        SyncMessageIndex();QueueTranscriptScroll();DrawDetails();Controls();
    }
    private void TranscriptViewChanged(object? sender,ScrollViewerViewChangedEventArgs e)
    {
        double offset=ChatScroll.VerticalOffset;
        if(ChatScroll.ScrollableHeight-offset<=EndTolerance)followTranscriptEnd=true;
        else if(offset<lastTranscriptOffset)followTranscriptEnd=false;
        lastTranscriptOffset=offset;
        UpdateLatestButton();UpdateMessageIndex();
        if(!e.IsIntermediate)ReadVisibleResult();
    }
    private void UpdateLatestButton()
    {
        LatestMessageButton.Visibility=ToVisibility(!followTranscriptEnd && current?.Messages.Count>0 &&
            ChatScroll.ScrollableHeight-ChatScroll.VerticalOffset>EndTolerance);
    }
    private void QueueTranscriptScroll()
    {
        if(transcriptScrollQueued || closing)return;
        // Read the measured extent after layout. More content can arrive before this callback runs.
        transcriptScrollQueued=DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>{
            transcriptScrollQueued=false;
            if(closing)return;
            if(ChatScroll.ScrollableHeight-ChatScroll.VerticalOffset<=EndTolerance)followTranscriptEnd=true;
            else if(followTranscriptEnd)
                ChatScroll.ChangeView(null,ChatScroll.ScrollableHeight,null,true);
            UpdateLatestButton();UpdateMessageIndex();
            ReadVisibleResult();
        });
    }
    private void GoToLatestMessage(object sender,RoutedEventArgs e)
    {
        jumpTarget=null;
        followTranscriptEnd=true;
        if(LatestMessageButton.FocusState==FocusState.Keyboard)Composer.Focus(FocusState.Keyboard);
        QueueTranscriptScroll();
    }
    private static bool IsOutcome(ChatLine line)=>line.Kind is "직접 답변" or "최종 보고" or "미해결 보고" or "오류" or "중지" or "반복 한도" or "복구";
    private static bool IsActivity(ChatLine line)=>line.Kind is "작업 보고" or "작업 실패" || line.Kind.StartsWith("위임",StringComparison.Ordinal);

    private void DrawTranscript(List<ChatLine> messages)
    {
        ChatLine? request=null;
        var activity=new List<ChatLine>();
        void FlushActivity()
        {
            foreach(var work in activity)Transcript.Children.Add(MessageView(work,request));
            activity.Clear();
        }
        foreach(var line in messages)
        {
            if(request!=null && IsActivity(line)){activity.Add(line);continue;}
            if(request!=null && IsOutcome(line))
            {
                Transcript.Children.Add(MessageView(line,request));
                if(activity.Count>0)
                {
                    Transcript.Children.Add(WorkLog(request,activity.ToArray()));
                    activity.Clear();
                }
                AddEvidenceLinks(request);
                continue;
            }
            FlushActivity();
            if(line.IsRequest)request=line;
            var view=MessageView(line,request);
            Transcript.Children.Add(view);
            if(line.Author=="나")messageAnchors.Add((line,view));
        }
        FlushActivity();
    }
    private Expander WorkLog(ChatLine request,ChatLine[] activity)
    {
        var reports=activity.Where(m=>m.Kind=="작업 보고").ToArray();
        var names=string.Join(", ",reports.Select(m=>m.Model?.Name??m.Author).Distinct());
        var label=reports.Length switch {0=>"위임 기록",1=>names+" · 작업 보고",_=>names+" · 작업 보고 "+reports.Length+"건"};
        var fold=(Expander)((DataTemplate)Surface.Resources["WorkLogTemplate"]).LoadContent();
        fold.Header=label;
        AutomationProperties.SetName(fold,label);
        fold.Expanding+=(_,_)=>{
            openWorkLogs.Add(request);
            if(fold.Content!=null)return;
            var feed=new StackPanel{Spacing=12};
            foreach(var step in activity)feed.Children.Add(MessageView(step,request));
            fold.Content=feed;
        };
        fold.Collapsed+=(_,_)=>openWorkLogs.Remove(request);
        fold.IsExpanded=openWorkLogs.Contains(request);
        return fold;
    }
    private FrameworkElement UserMessageView(ChatLine line)
    {
        var row=(StackPanel)((DataTemplate)Surface.Resources["UserMessageTemplate"]).LoadContent();
        var body=(TextBlock)row.FindName("UserBody");
        var content=(StackPanel)row.FindName("UserContent");
        var actions=(StackPanel)row.FindName("UserActions");
        var time=(TextBlock)row.FindName("SentTime");
        var copy=(Button)row.FindName("CopyMessage");
        var icon=(FontIcon)copy.Content;
        body.Text=line.Text;
        bool hasText=!string.IsNullOrWhiteSpace(line.Text);
        body.Visibility=copy.Visibility=ToVisibility(hasText);
        if(line.Files!=null)
            foreach(var file in line.Files)content.Children.Add(SmallButton(file.Name,()=>Preview(file,false)));
        time.Text=line.Time.ToLocalTime().ToString("t");
        AutomationProperties.SetName(time,"보낸 시각 "+time.Text);

        bool hovering=false, focused=false;
        void UpdateActions()
        {
            actions.Opacity=hovering || focused?1:0;
            if(actions.Opacity==0)icon.Glyph="\uE8C8";
        }
        row.PointerEntered+=(_,_)=>{hovering=true;UpdateActions();};
        row.PointerExited+=(_,_)=>{hovering=false;UpdateActions();};
        row.GettingFocus+=(_,e)=>{focused=e.FocusState!=FocusState.Pointer;UpdateActions();};
        row.LosingFocus+=(_,_)=>{focused=false;UpdateActions();};
        copy.Click+=(_,_)=>CopyMessage(line.Text,icon);
        return row;
    }
    private void CopyMessage(string source,FontIcon icon)
    {
        try
        {
            var data=new DataPackage();
            data.SetText(source);
            Clipboard.SetContent(data);
            icon.Glyph="\uE73E";
        }
        catch(Exception ex){Notify("메시지를 복사하지 못했습니다. "+ex.Message);}
    }
    private FrameworkElement WithReportCopy(FrameworkElement content,string source)
    {
        if(string.IsNullOrEmpty(source))return content;
        var row=new Grid{Background=new SolidColorBrush(Microsoft.UI.Colors.Transparent),ColumnSpacing=4};
        row.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
        row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        var icon=new FontIcon{Glyph="\uE8C8",FontSize=13};
        var button=new Button{Content=icon,Style=(Style)Surface.Resources["QuietButton"],Width=28,Height=26,MinWidth=0,MinHeight=0,
            Padding=new(3),VerticalAlignment=VerticalAlignment.Top,Opacity=0};
        AutomationProperties.SetName(button,"응답 전문 복사");
        ToolTipService.SetToolTip(button,"응답 전문 복사");
        bool hovered=false;
        void Update()
        {
            button.Opacity=hovered || button.FocusState is FocusState.Keyboard or FocusState.Programmatic?1:0;
            if(button.Opacity==0)icon.Glyph="\uE8C8";
        }
        row.PointerEntered+=(_,_)=>{hovered=true;Update();};
        row.PointerExited+=(_,_)=>{hovered=false;Update();};
        button.GotFocus+=(_,_)=>Update();
        button.LostFocus+=(_,_)=>Update();
        button.Click+=(_,_)=>CopyMessage(source,icon);
        row.Children.Add(content);Grid.SetColumn(button,1);row.Children.Add(button);
        return row;
    }
    private static DataTemplate? SpeakerLogo(ModelChoice? model,string author,bool codexWorker=false)
    {
        string identity=model==null?author:model.Id+" "+model.Name;
        string? key=identity.Contains("Gemini",StringComparison.OrdinalIgnoreCase) || identity=="Neon" ? "GeminiLogo" :
            codexWorker || identity.Contains("GPT",StringComparison.OrdinalIgnoreCase) ||
            identity.Contains("Codex",StringComparison.OrdinalIgnoreCase) || identity.EndsWith("Astra",StringComparison.OrdinalIgnoreCase) ? "OpenAILogo" : null;
        return key==null?null:(DataTemplate)Application.Current.Resources[key];
    }
    private FrameworkElement MessageView(ChatLine line,ChatLine? request)
    {
        if(line.Author=="나")return UserMessageView(line);
        var tile=new StackPanel{Spacing=4};
        string kind=line.WorkerTitle==null?line.Kind:line.WorkerTitle+" · "+line.Kind;
        var caption=Text($"{line.Author}    {kind}    {line.Time:HH:mm}",12,true);
        caption.Opacity=.82;
        tile.Children.Add(caption);
        var report=new ReportText(string.IsNullOrWhiteSpace(line.Text) && line.Files?.Length>0?"첨부 파일":line.Text);
        string value=report.Plain;
        int previewLength=line.Kind=="직접 답변"?value.Length:PreviewLength(value);
        var body=Text("",14);
        void RenderBody(bool full)
        {
            bool clipped=!full && previewLength<value.Length;
            report.Render(body,clipped?previewLength:value.Length,clipped);
        }
        RenderBody(expanded.Contains(line));
        if(value.Length>0)tile.Children.Add(body);
        if(line.Workers is {Length:>0} workers)
        {
            var cards=new ItemsControl{ItemsSource=workers,ItemTemplate=(DataTemplate)Surface.Resources["ParallelWorkerTemplate"]};
            AutomationProperties.SetName(cards,"병렬 작업 세션");
            tile.Children.Add(cards);
        }
        if(previewLength<value.Length)
        {
            var toggle=new Button{Content="보고 전문 펼치기",Padding=new(6,2,6,2),FontSize=12};
            void Update(){bool full=expanded.Contains(line);RenderBody(full);toggle.Content=full?"전문 접기":"보고 전문 펼치기";}
            toggle.Click+=(_,_)=>{if(!expanded.Remove(line))expanded.Add(line);Update();};
            if(expanded.Contains(line))toggle.Content="전문 접기";
            tile.Children.Add(toggle);
        }
        if(line.Files!=null)foreach(var file in line.Files)tile.Children.Add(SmallButton(file.Name,()=>Preview(file,false)));
        if(line.Assignment!=null)
            tile.Children.Add(SmallButton(line.IsReviewReport?"검증 근거 열기":"위임 지시와 실행 기록",()=>
                ShowDetail(line.IsReviewReport?1:0,request,line)));
        var logo=SpeakerLogo(line.Model,line.Author,line.Kind is "작업 보고" or "작업 실패");
        var copyable=WithReportCopy(tile,line.Text);
        if(logo==null)return new Border{Child=copyable,Padding=new(3,2,4,2)};
        var row=new Grid{ColumnSpacing=8,Padding=new(3,2,4,2)};
        row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        row.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
        var avatar=new ContentPresenter{Content=line.Author,ContentTemplate=logo,Width=19,Height=19,VerticalAlignment=VerticalAlignment.Top};
        AutomationProperties.SetAccessibilityView(avatar,Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        row.Children.Add(avatar);
        Grid.SetColumn(copyable,1);row.Children.Add(copyable);
        return row;
    }
    private void AddEvidenceLinks(ChatLine request)
    {
        var turn=ForRequest(request);
        var reviews=ReviewsSinceLastEdit(turn);
        var links=new StackPanel{Orientation=ComposeBox.ActualWidth>=480?Orientation.Horizontal:Orientation.Vertical,Spacing=6};
        links.SizeChanged+=(_,e)=>links.Orientation=e.NewSize.Width>=480?Orientation.Horizontal:Orientation.Vertical;
        void Link(string label,Action open)
        {
            var button=SmallButton(label,open);
            button.Style=(Style)Surface.Resources["EvidenceLink"];
            links.Children.Add(button);
        }
        if(request.Changes is {State:"captured"} change)
            Link($"변경 {change.FileCount}개 파일 보기",()=>ShowDetail(2,request));
        else if(request.Changes is {State:"pending" or "unavailable"})
            Link("변경 수집 상태 보기",()=>ShowDetail(2,request));
        if(reviews.Count>0)Link(CheckLabel(reviews)+" · 근거 보기",()=>ShowDetail(1,request));
        else if(turn.Any(m=>m.IsEditAssignment))
            Link("최근 수정 미검증 · 검증 기록",()=>ShowDetail(1,request));
        if(links.Children.Count>0)Transcript.Children.Add(links);
    }
    private void DrawDetails()
    {
        if(!ready)return;
        DetailTabs.SelectedItem=detailMode switch{2=>ChangesTab,1=>ChecksTab,_=>WorkerTab};
        var requests=current?.Messages.Where(m=>m.IsRequest).ToList()??[];
        if(followLatest || inspectedRequest==null || !requests.Any(m=>ReferenceEquals(m,inspectedRequest)))
            inspectedRequest=requests.LastOrDefault();
        populatingTurns=true;
        try
        {
            var items=requests.Select((m,i)=>new RequestItem(m,$"요청 {i+1} · {Clip(m.Text.Split('\n')[0],38)}")).ToList();
            TurnPicker.ItemsSource=items;
            TurnPicker.SelectedItem=items.FirstOrDefault(m=>ReferenceEquals(m.Request,inspectedRequest));
        }
        finally{populatingTurns=false;}
        Details.Children.Clear();if(!detailsOpen)return;
        var messages=ForRequest(inspectedRequest);
        if(detailMode==2)
        {
            DrawChanges(inspectedRequest?.Changes);
            var verified=ReviewsSinceLastEdit(messages);
            if(verified.Count>0)
            {
                Details.Children.Add(SmallButton(CheckLabel(verified)+" · 검증 근거",()=>ShowDetail(1,inspectedRequest)));
                foreach(var check in LatestChecks(verified))
                {
                    string mark=check.Status switch{"pass"=>"✓ 통과","fail"=>"× 실패",_=>"· 미확인"};
                    Details.Children.Add(Text(mark+"   "+check.Criterion,13));
                }
            }
            return;
        }
        if(detailMode==1)
        {
            var reports=messages.Where(m=>m.IsReviewReport).Reverse().ToList();
            var latestEdit=messages.ToList().FindLastIndex(m=>m.IsEditAssignment);
            if(selectedWorker?.IsReviewReport==true && reports.Remove(selectedWorker))reports.Insert(0,selectedWorker);
            if(reports.Count==0)Details.Children.Add(Text("이 요청에 독립 검증 보고가 아직 없습니다.",13));
            foreach(var report in reports)
            {
                bool prior=latestEdit>=0 && messages.Take(latestEdit).Contains(report);
                Details.Children.Add(Text($"{report.Author} · {report.Time:HH:mm}"+(prior?" · 이전 수정 단계":""),14,true));
                if(report.Checks!=null)foreach(var check in report.Checks)
                {
                    var state=check.Status switch{"pass"=>"통과","fail"=>"실패",_=>"미확인"};
                    Details.Children.Add(Text(state+" · "+check.Criterion,13,true));Details.Children.Add(Text(check.Evidence,13));
                }
                Details.Children.Add(FoldReport("검증 보고 전문",report.Text,report.Checks is not {Length:>0}));
                if(report.Assignment!=null)Details.Children.Add(Fold("위임 지시",report.Assignment));
                if(report.SessionId!=null)Details.Children.Add(Fold("세션 ID",report.SessionId));
            }
            return;
        }
        var workers=messages.Where(m=>m.Assignment!=null || m.Kind=="작업 보고").ToList();
        var selected=selectedWorker!=null && workers.Contains(selectedWorker)?selectedWorker:workers.LastOrDefault();
        if(selected!=null)
        {
            Details.Children.Add(Text(selected.Author+" · "+(selected.WorkerTitle??selected.Kind),15,true));
            if(selected.Assignment!=null)Details.Children.Add(Fold("위임 지시",selected.Assignment,true));
            Details.Children.Add(FoldReport("보고 전문",selected.Text,true));
            if(selected.SessionId!=null)Details.Children.Add(Fold("세션 ID",selected.SessionId));
        }
        else if(messages.LastOrDefault() is {Kind:"직접 답변"})
            Details.Children.Add(Text("지휘 모델이 직접 답변했습니다.",13));
        else Details.Children.Add(Text("이 요청에 위임 기록이 아직 없습니다.",13));
        Details.Children.Add(Text("실행 기록",13,true));
        foreach(var m in messages)
        {
            if(workers.Contains(m))Details.Children.Add(SmallButton($"{m.Time:HH:mm}  {m.Author} · {m.WorkerTitle??m.Kind}",()=>ShowDetail(0,inspectedRequest,m)));
            else Details.Children.Add(Text($"{m.Time:HH:mm}  {m.Author} · {m.Kind}",12));
        }
    }
    private static Expander Fold(string label,string content,bool open=false)=>new(){
        Header=label,Content=Text(content,13),IsExpanded=open,HorizontalAlignment=HorizontalAlignment.Stretch,
        HorizontalContentAlignment=HorizontalAlignment.Stretch};
    private Expander FoldReport(string label,string source,bool open)
    {
        var report=new ReportText(source);
        var body=Text("",13);
        report.Render(body,report.Plain.Length);
        return new Expander{Header=label,Content=WithReportCopy(body,source),IsExpanded=open,
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch};
    }

    private void DrawChanges(ChangeSet? set)
    {
        if(set?.State!="captured")
        {
            string message=set?.State switch{"no-edit"=>"이 요청은 파일 수정을 실행하지 않았습니다.",
                "pending"=>"변경 비교가 진행 중이거나 실행이 중단됐습니다.","unavailable"=>"변경을 비교할 수 없습니다.",
                _=>"이전 버전의 요청에는 변경 기록이 없습니다."};
            Details.Children.Add(Text(message,13));
            if(!string.IsNullOrWhiteSpace(set?.Note))Details.Children.Add(Text(set.Note,12));
            return;
        }
        Details.Children.Add(Text($"변경 파일 {set.FileCount}개",15,true));
        if(!string.IsNullOrWhiteSpace(set.Note))Details.Children.Add(Text(set.Note,12));
        foreach(var file in set.Files)
        {
            string counts=file.Added.HasValue?$"  +{file.Added} −{file.Removed}":"";
            var label=Text($"{file.Kind} · {file.Path}{counts}",13,true);
            var fold=new Expander{Header=label,HorizontalAlignment=HorizontalAlignment.Stretch,
                HorizontalContentAlignment=HorizontalAlignment.Stretch};
            AutomationProperties.SetName(fold,$"{file.Kind} {file.Path}{counts}");
            fold.Expanding+=(_,_)=>{if(fold.Content==null)fold.Content=PatchView(file.Patch);};
            Details.Children.Add(fold);
            if(ReferenceEquals(file,set.Files[0]))fold.IsExpanded=true;
        }
        Details.Children.Add(Fold("비교 범위","첫 수정 직전과 마지막 수정 직후의 작업 폴더를 비교합니다. 같은 시간의 외부 편집도 포함될 수 있습니다. 512 KiB 이하 파일은 내용 해시로, 더 큰 파일은 크기와 수정 시각으로 비교합니다. 본문은 메모리 한도 안에서 보존합니다. 버전 관리 폴더, node_modules, Unity 캐시와 연결 경로는 제외합니다."));
    }
    private FrameworkElement PatchView(string patch)
    {
        var panel=new StackPanel();
        // Group neighboring lines of the same kind to avoid one WinUI control per line.
        var group=new List<string>();char last='\0';
        void Flush()
        {
            if(group.Count==0)return;
            var block=Text(string.Join("\n",group),12);block.FontFamily=new FontFamily("Cascadia Mono, Consolas");
            var wrap=new Border{Child=block,Padding=new(4,0,2,0)};
            if(last=='+' || last=='-')wrap.Background=new SolidColorBrush(last=='+'?Color.FromArgb(48,39,165,96):Color.FromArgb(48,212,77,65));
            panel.Children.Add(wrap);group.Clear();
        }
        foreach(var line in patch.Replace("\r","").Split('\n'))
        {
            char kind=line.Length>0?line[0]:' ';
            if(kind!=last)Flush();last=kind;group.Add(line);
        }
        Flush();return panel;
    }
}
