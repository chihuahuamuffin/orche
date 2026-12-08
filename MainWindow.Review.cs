using LocalWorkbench.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LocalWorkbench;

public sealed partial class MainWindow
{
    private sealed record RequestItem(ChatLine Request,string Label)
    {
        public override string ToString()=>Label;
    }
    private readonly SemaphoreSlim thumbnailSlots=new(4,4);
    private long thumbnailGeneration;
    private CancellationTokenSource? thumbnailRequests;
    private bool smallNav,reviewNav;
    private bool followTranscriptEnd=true,transcriptScrollQueued;
    private double lastTranscriptOffset;
    private const double EndTolerance=2;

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
        PmSessionScroll.Visibility=ToVisibility(detailsOpen && pmDetailSession!=null);
        WorkerDetailsBody.Visibility=ToVisibility(pmDetailSession==null);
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
        pmDetailSession=null;detailsOpen=!detailsOpen;reviewNav=false;LayoutPanels();if(detailsOpen)DrawDetails();
    }
    private void DetailTab(SelectorBar sender,SelectorBarSelectionChangedEventArgs e)
    {
        if(ready && int.TryParse(sender.SelectedItem?.Tag?.ToString(),out var index) && index!=detailMode)
        {detailMode=index;DrawDetails();}
    }
    private string? detailWorkerId;
    private void ShowDetail(int mode,ChatLine? request,ChatLine? worker=null,string? workerId=null)
    {
        detailWorkerId=workerId;pmDetailSession=null;followLatest=false;inspectedRequest=request;selectedWorker=worker;
        if(!detailsOpen)reviewNav=false;
        detailMode=mode;detailsOpen=true;LayoutPanels();DrawDetails();
        DetailScroll.ChangeView(null,0,null,true);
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
        PreserveReadingPosition();
        UpdateProjectHeading();
        UpdateModelButton(ComposeTools.ActualWidth);
        bool empty=current==null || current.Messages.Count==0;
        Welcome.Visibility=ToVisibility(empty);WelcomeOpen.Visibility=ToVisibility(current==null);
        WelcomeTitle.Text=current==null?"어느 프로젝트에서 작업할까요?":current.Board!=null?"PM에게 어떤 일을 맡길까요?":"어떤 작업을 맡길까요?";
        WelcomeHint.Text=current==null?"작업할 로컬 폴더를 선택하세요.":"증상이나 원하는 결과를 적고, 필요한 캡처를 붙여넣으세요.";
        ChatStatus.Text=current?.Status??"";ChatStatus.Visibility=ToVisibility(!empty && current?.Board==null);
        DetailsButton.IsEnabled=!empty;
        activeWorkerCard=null;
        thumbnailGeneration++;
        thumbnailRequests?.Cancel();
        thumbnailRequests?.Dispose();
        thumbnailRequests=null;
        messageTimes.Clear();messageAnchors.Clear();lineViews.Clear();Transcript.Children.Clear();DraftAttachments.Children.Clear();
        if(current!=null)
        {
            DrawTranscript(current.Messages);
            foreach(var file in current.DraftFiles)
                DraftAttachments.Children.Add(file.IsImage?DraftImage(current,file):SmallButton(file.Name,()=>Preview(file,true)));
        }
        RefreshMessageTimes();
        SyncMessageIndex();QueueTranscriptScroll();DrawDetails();Controls();UpdateLivePreview();
        RefreshIndexAfterLayout();
    }
    private void TranscriptViewChanged(object? sender,ScrollViewerViewChangedEventArgs e)
    {
        UpdateLiveActivity();
        double offset=ChatScroll.VerticalOffset;
        if(pendingScrollKey!=null)return;
        if(ChatScroll.ScrollableHeight-offset<=EndTolerance)followTranscriptEnd=true;
        else if(offset<lastTranscriptOffset)followTranscriptEnd=false;
        lastTranscriptOffset=offset;
        UpdateLatestButton();UpdateMessageIndex();
        if(!e.IsIntermediate)ReadVisibleResult();
    }
    private void UpdateLatestButton()
    {
        var next=NextUnreadOutsideView();
        UnreadMessageButton.Visibility=ToVisibility(next!=null);
        if(next!=null)
        {
            bool above=lineViews.TryGetValue(next.NavigationKey,out var v) && v.ActualHeight>0 && ViewTop(v)<0;
            UnreadMessageButton.Content=(above?"미확인 보고":"새 보고")+" "+current!.Messages.Count(m=>m.PmUnread)+"건"+(above?" ↑":" ↓");
        }
        LatestMessageButton.Visibility=ToVisibility(current!=null &&
            ChatScroll.ScrollableHeight-ChatScroll.VerticalOffset>0.5);
    }
    private void QueueTranscriptScroll()
    {
        if(transcriptScrollQueued || closing)return;
        // Read the measured extent after layout. More content can arrive before this callback runs.
        transcriptScrollQueued=DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,()=>{
            transcriptScrollQueued=false;
            if(closing)return;
            if(pendingScrollKey!=null)
            {
                if(!ApplyReadingPosition())return;
            }
            else if(followTranscriptEnd && ChatScroll.ScrollableHeight-ChatScroll.VerticalOffset>0.5)
                ChatScroll.ChangeView(null,ChatScroll.ScrollableHeight,null,true);
            UpdateLatestButton();UpdateMessageIndex();
            ReadVisibleResult();
        });
    }
    private void GoToLatestMessage(object sender,RoutedEventArgs e)
    {
        jumpTarget=null;
        pendingScrollKey=null;
        followTranscriptEnd=true;
        if(LatestMessageButton.FocusState==FocusState.Keyboard)Composer.Focus(FocusState.Keyboard);
        ChatScroll.UpdateLayout();
        ChatScroll.ChangeView(null,ChatScroll.ScrollableHeight,null,true);
        QueueTranscriptScroll();
    }
    private void DrawTranscript(List<ChatLine> messages)
    {
        ChatLine? request=null;
        StackPanel? reportLinks=null;
        var attempts=messages.SelectMany(m=>m.Run?.Attempts??[]).ToLookup(j=>j.Id);
        var grouped=new HashSet<string>();
        activeWorkerCard=null;
        foreach(var line in messages)
        {
            if(TranscriptPresentation.IsWorkerReport(line) && request is {} owner)
            {
                if(line.WorkerId!=null && grouped.Contains(line.WorkerId))continue;
                if(reportLinks==null)
                {
                    reportLinks=new StackPanel{Spacing=2};
                    Transcript.Children.Add(reportLinks);
                }
                string label=TranscriptPresentation.WorkerReportLabel(line);
                var link=SmallButton(label,()=>ShowDetail(0,owner,line));
                link.HorizontalAlignment=HorizontalAlignment.Left;
                link.MaxWidth=double.PositiveInfinity;
                link.Content=new TextBlock{Text=label+"  ›",MaxLines=1,TextTrimming=TextTrimming.CharacterEllipsis};
                AutomationProperties.SetName(link,label);
                ToolTipService.SetToolTip(link,label);
                reportLinks.Children.Add(link);
                continue;
            }
            reportLinks=null;
            if(line.IsRequest)request=line;
            if(!followTranscriptEnd && line.PmUnread && line.ReportUpdatedAt==null && unreadBoundaryKey==null)
                unreadBoundaryKey=line.NavigationKey;
            if(line.NavigationKey==unreadBoundaryKey && line.ReportUpdatedAt==null)
                Transcript.Children.Add(UnreadBoundary());
            var view=MessageView(line,request);
            lineViews[line.NavigationKey]=view;
            if(line.PmUnread)
            {
                view.Tag=line;
                view.EffectiveViewportChanged+=(_,_)=>{if(line.PmUnread)QueueTranscriptScroll();};
            }
            Transcript.Children.Add(view);
            if(request!=null && line.Kind.StartsWith("위임") &&
                (line.Workers ?? attempts[line.AssignedWorkerId??""].Take(1).ToArray()) is {Length:>0} jobs)
            {
                foreach(var job in jobs)grouped.Add(job.Id);
                var turn=ForRequest(request);
                bool active=CurrentRun!=null && ReferenceEquals(request,messages.LastOrDefault(m=>m.IsRequest)) &&
                    (jobs.Any(j=>j.Status is "대기" or "실행 중") || ReferenceEquals(line,turn.LastOrDefault(m=>m.Kind.StartsWith("위임")))) && !turn.Any(TranscriptPresentation.IsOutcome);
                var card=WorkerSummaryCard(line,request,jobs,turn,active);
                Transcript.Children.Add(card);
                if(active)activeWorkerCard=card;
            }
            if(line.Author=="나")messageAnchors.Add((line,view));
            if(line.ProgressNotes is {Count:>0} && current!=null)
                Transcript.Children.Add(ProgressHistoryView(current,line));
            if(request!=null && TranscriptPresentation.IsOutcome(line))AddEvidenceLinks(request);
        }
    }
    private Expander? activeWorkerCard;
    private readonly Dictionary<ChatLine,(bool Active,bool Open)> workerFolds=new(ReferenceEqualityComparer.Instance);
    private static FrameworkElement RoleMark(string role)
    {
        string template=role switch {"워커"=>"WorkerRoleIcon","프로젝트 PM"=>"PmRoleIcon",_=>"LeaderRoleIcon"};
        var icon=new ContentPresenter{Content=role,ContentTemplate=(DataTemplate)Application.Current.Resources[template],
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom};
        ToolTipService.SetToolTip(icon,role);
        AutomationProperties.SetName(icon,role);
        AutomationProperties.SetAccessibilityView(icon,Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
        return icon;
    }

    private static Grid SpeakerAvatar(FrameworkElement logo,string? role)
    {
        var avatar=new Grid{Width=32,Height=32,VerticalAlignment=VerticalAlignment.Top};
        logo.Width=logo.Height=28;
        logo.HorizontalAlignment=HorizontalAlignment.Left;
        logo.VerticalAlignment=VerticalAlignment.Top;
        avatar.Children.Add(logo);
        if(role!=null)
        {
            avatar.Children.Add(RoleMark(role));
            ToolTipService.SetToolTip(avatar,role);
        }
        return avatar;
    }

    private static FrameworkElement ProgressLabel(FrameworkElement label, ModelChoice? speaker, string name, bool worker=false,string? role=null)
    {
        if(SpeakerLogo(speaker,name,worker) is not {} logo)return label;
        var row=new Grid{ColumnSpacing=6};
        row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        row.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        var icon=new ContentPresenter{Content=name,ContentTemplate=logo,Width=16,Height=16,VerticalAlignment=VerticalAlignment.Center};
        AutomationProperties.SetAutomationId(icon,"ProgressSpeakerLogo");
        row.Children.Add(SpeakerAvatar(icon,role??(worker?"워커":"세션 리더")));
        label.VerticalAlignment=VerticalAlignment.Center;
        Grid.SetColumn(label,1);row.Children.Add(label);
        return row;
    }
    private Expander WorkerSummaryCard(ChatLine assignment,ChatLine owner,WorkerRun[] jobs,IReadOnlyList<ChatLine> turn,bool active)
    {
        var content=new StackPanel{Spacing=8};
        var reports=turn.Where(TranscriptPresentation.IsWorkerReport).ToLookup(m=>m.WorkerId);
        int received=jobs.Count(j=>reports[j.Id].Any());
        var models=jobs.Select(j=>j.AssignedModel?.Name??"작업자").Distinct().ToArray();
        string model=string.Join(" / ",models);
        string stage=jobs.Length==1?jobs[0].Title:"병렬 작업 "+jobs.Length+"건";
        var heading=new StackPanel{Spacing=3};
        heading.Children.Add(ProgressLabel(Text(model,12,true),jobs[0].AssignedModel,model,true));
        heading.Children.Add(Text($"{stage}　·　보고 {received}/{jobs.Length}",13,true));
        var card=new Expander{Header=heading,Content=content,
            IsExpanded=workerFolds.TryGetValue(assignment,out var fold) && fold.Active==active?fold.Open:active,
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch};
        AutomationProperties.SetAutomationId(card,"WorkerSummary");
        card.Expanding+=(_,_)=>workerFolds[assignment]=(active,true);
        card.Collapsed+=(_,_)=>workerFolds[assignment]=(active,false);
        foreach(var job in jobs)
        {
            var report=reports[job.Id].FirstOrDefault();
            var row=new StackPanel{Spacing=1};
            FrameworkElement title=report!=null?SmallButton(TranscriptPresentation.WorkerReportLabel(report),()=>ShowDetail(0,owner,report)):Text(job.DisplayTitle,13,true);
            if(report!=null)AddRecipients(row,report);
            row.Children.Add(ProgressLabel(title,job.AssignedModel,job.AssignedModel?.Name??"작업자",true));
            var status=Text("",12);
            var summary=Text("",13);
            summary.MaxLines=2;summary.TextTrimming=TextTrimming.CharacterEllipsis;
            string prose=ReportText.ToPlainSummary(report?.Text??job.Task);
            var sentenceEnd=System.Text.RegularExpressions.Regex.Match(prose,@"[.!?。](?=\s)");
            string fallback=Clip(sentenceEnd.Success?prose[..(sentenceEnd.Index+1)]:prose,220);
            void Refresh()
            {
                status.Text=report!=null?report.Kind=="작업 실패"?"실패":"보고 도착":job.Detail;
                summary.Text=report==null && job.PublicUpdate.Length>0?job.PublicUpdate:fallback;
            }
            void Changed(object? sender,System.ComponentModel.PropertyChangedEventArgs args)=>Refresh();
            row.Loaded+=(_,_)=>{job.PropertyChanged+=Changed;Refresh();};
            row.Unloaded+=(_,_)=>job.PropertyChanged-=Changed;
            Refresh();row.Children.Add(status);row.Children.Add(summary);content.Children.Add(row);
        }
        return card;
    }
    private Expander ProgressHistoryView(Conversation chat,ChatLine line)
    {
        var history=new Expander{Header="진행 기록",HorizontalAlignment=HorizontalAlignment.Stretch,
            HorizontalContentAlignment=HorizontalAlignment.Stretch};
        AutomationProperties.SetAutomationId(history,"ProgressHistory");
        history.Expanding+=(_,_)=>{
            expandedProgress.Add(line);
            var items=new StackPanel{Spacing=8};
            foreach(var note in line.ProgressNotes!)
            {
                items.Children.Add(ProgressLabel(Text($"{note.Model.Name} · {note.Time:HH:mm}",12,true),note.Model,note.Model.Name,role:chat.Board!=null?"프로젝트 PM":"세션 리더"));
                var body=Text(note.Display,13);
                items.Children.Add(body);
                var retry=SmallButton("한국어로 다시 보기",()=>_=LocalizeProgress(chat,note));
                items.Children.Add(retry);
                var original=Fold("원문 보기",note.Original);
                items.Children.Add(original);
                void Refresh()
                {
                    body.Text=note.Display;
                    retry.Visibility=ToVisibility(!note.Translating && note.LocalizedLength<note.Original.Length);
                }
                void Changed(object? sender,System.ComponentModel.PropertyChangedEventArgs args)=>Refresh();
                body.Loaded+=(_,_)=>{note.PropertyChanged+=Changed;Refresh();};
                body.Unloaded+=(_,_)=>note.PropertyChanged-=Changed;
                Refresh();
            }
            history.Content=items;
        };
        history.Collapsed+=(_,_)=>{expandedProgress.Remove(line);history.Content=null;};
        history.IsExpanded=expandedProgress.Contains(line);
        return history;
    }
    // Consecutive images share a row when both cells fit the measured bubble.
    private sealed class ThumbnailPair : Panel
    {
        private const double CellWidth=144, Gap=6;
        private bool twoColumns;

        protected override Size MeasureOverride(Size available)
        {
            double width=Math.Min(CellWidth,available.Width);
            foreach(var child in Children)child.Measure(new Size(width,available.Height));
            Size first=Children[0].DesiredSize;
            if(Children.Count==1)return first;
            Size second=Children[1].DesiredSize;
            twoColumns=available.Width>=2*CellWidth+Gap;
            return twoColumns
                ?new Size(first.Width+Gap+second.Width,Math.Max(first.Height,second.Height))
                :new Size(Math.Max(first.Width,second.Width),first.Height+Gap+second.Height);
        }
        protected override Size ArrangeOverride(Size final)
        {
            double width=Math.Min(CellWidth,final.Width);
            Size first=Children[0].DesiredSize;
            Children[0].Arrange(new Rect(0,0,Math.Min(width,first.Width),first.Height));
            if(Children.Count==2)
            {
                Children[1].Arrange(new Rect(twoColumns?first.Width+Gap:0,twoColumns?0:first.Height+Gap,width,Children[1].DesiredSize.Height));
            }
            return final;
        }
    }

    private Grid DraftImage(Conversation chat,Attachment file)
    {
        var tile=new Grid{Width=88,Height=64,Background=new SolidColorBrush(Microsoft.UI.Colors.Transparent)};
        var preview=ThumbnailButton(file,88,64,draft:true);
        preview.HorizontalAlignment=HorizontalAlignment.Stretch;
        preview.VerticalAlignment=VerticalAlignment.Stretch;
        tile.Children.Add(preview);
        var remove=new Button{Content=new FontIcon{Glyph="\uE711",FontSize=11},Width=24,Height=24,
            MinWidth=0,MinHeight=0,Padding=new Thickness(0),Margin=new Thickness(2),CornerRadius=new CornerRadius(12),
            Background=(Brush)Application.Current.Resources["StudioRaised"],HorizontalAlignment=HorizontalAlignment.Right,
            VerticalAlignment=VerticalAlignment.Top,Visibility=Visibility.Collapsed};
        ToolTipService.SetToolTip(remove,"첨부 제거");
        AutomationProperties.SetName(remove,file.Name+" 첨부 제거");
        remove.Click+=(_,_)=>RemoveDraftAttachment(chat,file);
        tile.Children.Add(remove);
        bool hovered=false;
        void Update()=>remove.Visibility=ToVisibility(hovered || preview.FocusState!=FocusState.Unfocused || remove.FocusState!=FocusState.Unfocused);
        tile.AddHandler(UIElement.PointerEnteredEvent,new Microsoft.UI.Xaml.Input.PointerEventHandler((_,_)=>{hovered=true;Update();}),true);
        tile.AddHandler(UIElement.PointerMovedEvent,new Microsoft.UI.Xaml.Input.PointerEventHandler((_,_)=>{
            if(!hovered){hovered=true;Update();}
        }),true);
        tile.PointerExited+=(_,_)=>{hovered=false;Update();};
        tile.GotFocus+=(_,_)=>Update();
        tile.LostFocus+=(_,_)=>DispatcherQueue.TryEnqueue(Update);
        return tile;
    }

    private Button ThumbnailButton(Attachment file,int width,int height,bool draft=false)
    {
        long generation=thumbnailGeneration;
        var token=(thumbnailRequests??=new()).Token;
        Button button=null!;
        button=SmallButton(file.Name,()=>Preview(file,draft,Fallback));
        void Fallback()
        {
            if(closing || generation!=thumbnailGeneration)return;
            button.ClearValue(Control.BorderThicknessProperty);
            button.Content=file.Name;
            button.Padding=new Thickness(7,3,7,3);
        }
        button.MaxWidth=width;
        ToolTipService.SetToolTip(button,file.Name);
        AutomationProperties.SetName(button,file.Name);
        button.Loaded+=Load;
        async void Load(object sender,RoutedEventArgs args)
        {
            button.Loaded-=Load;
            bool obsolete()=>closing || generation!=thumbnailGeneration;
            if(obsolete())return;
            try{await thumbnailSlots.WaitAsync(token);}
            catch(OperationCanceledException){return;}
            try
            {
                if(obsolete())return;
                double scale=button.XamlRoot.RasterizationScale;
                var stored=await StorageFile.GetFileFromPathAsync(file.Path);
                using var stream=await stored.OpenReadAsync();
                if(obsolete())return;
                var decoder=await BitmapDecoder.CreateAsync(stream);
                if(obsolete())return;
                double ratio=Math.Min(1,Math.Min(width*scale/decoder.OrientedPixelWidth,height*scale/decoder.OrientedPixelHeight));
                var source=new BitmapImage {
                    DecodePixelWidth=Math.Max(1,(int)(decoder.OrientedPixelWidth*ratio)),
                    DecodePixelHeight=Math.Max(1,(int)(decoder.OrientedPixelHeight*ratio))
                };
                var image=new Image{MaxWidth=width,MaxHeight=height,Stretch=Stretch.Uniform};
                bool failed=false;
                image.ImageFailed+=(_,_)=>{failed=true;Fallback();};
                stream.Seek(0);
                await source.SetSourceAsync(stream);
                if(obsolete())return;
                image.Source=source;
                if(failed)return;
                button.BorderThickness=new Thickness(0);
                button.Padding=new Thickness(0);
                button.Content=new Border{CornerRadius=new CornerRadius(6),Child=image};
                if(draft)AutomationProperties.SetAutomationId(button,"DraftImageThumbnail");
            }
            catch(Exception){Fallback();}
            finally{thumbnailSlots.Release();}
        }
        return button;
    }

    private FrameworkElement UserMessageView(ChatLine line)
    {
        var row=(StackPanel)((DataTemplate)Surface.Resources["UserMessageTemplate"]).LoadContent();
        var body=(TextBlock)row.FindName("UserBody");
        var attachments=(StackPanel)row.FindName("UserAttachments");
        var actions=(StackPanel)row.FindName("UserActions");
        var time=(ContentPresenter)row.FindName("SentTime");
        var copy=(Button)row.FindName("CopyMessage");
        var icon=(FontIcon)copy.Content;
        var source=line.Text.ReplaceLineEndings("\n");
        var lines=source.Split('\n');
        if(source.Length>1200 || lines.Length>10)
        {
            var head=Clip(string.Join("\n",lines.Take(4)),280);
            var tail=string.Join("\n",lines.TakeLast(Math.Min(2,Math.Max(1,lines.Length-4)))).TrimEnd();
            if(tail.Length>140){int start=tail.Length-140;if(char.IsLowSurrogate(tail[start]))start++;tail=tail[start..];}
            var preview=head.TrimEnd()+"\n…\n"+tail;
            var toggle=new Button{Padding=new(6,2,6,2),FontSize=12};
            void Draw(){bool open=expanded.Contains(line);body.Text=open?line.Text:preview;toggle.Content=open?"메시지 접기":"메시지 전체 보기";}
            toggle.Click+=(_,_)=>{if(!expanded.Remove(line))expanded.Add(line);Draw();};
            ((StackPanel)row.FindName("UserContent")).Children.Insert(1,toggle);
            Draw();
        }
        else body.Text=line.Text;
        if(line.Recipient!=null){var mentions=new StackPanel();AddRecipients(mentions,line);((StackPanel)row.FindName("UserContent")).Children.Insert(0,mentions);}
        bool hasText=!string.IsNullOrWhiteSpace(line.Text);
        body.Visibility=copy.Visibility=ToVisibility(hasText);
        if(line.Files is {Length:>0} files)
        {
            attachments.Visibility=Visibility.Visible;
            bool multiple=files.Count(file=>file.IsImage)>1;
            ThumbnailPair? pair=null;
            foreach(var file in files)
            {
                if(!file.IsImage)
                {
                    attachments.Children.Add(SmallButton(file.Name,()=>Preview(file,false)));
                    pair=null;
                    continue;
                }
                var button=ThumbnailButton(file,multiple?144:320,multiple?108:200);
                if(!multiple){attachments.Children.Add(button);continue;}
                if(pair==null || pair.Children.Count==2)
                {
                    pair=new ThumbnailPair();
                    attachments.Children.Add(pair);
                }
                pair.Children.Add(button);
            }
        }
        time.Content=MessageTime(line);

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
    private Button ReportCopyButton(string label,string name,string id,string source)
    {
        var icon=new FontIcon{Glyph="\uE8C8",FontSize=13};
        var content=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5};
        content.Children.Add(icon);
        content.Children.Add(new TextBlock{Text=label,FontSize=12,VerticalAlignment=VerticalAlignment.Center});
        var button=new Button{Content=content,Style=(Style)Surface.Resources["QuietButton"],Padding=new(6,3,6,3)};
        AutomationProperties.SetName(button,name);
        AutomationProperties.SetAutomationId(button,id);
        ToolTipService.SetToolTip(button,name);
        button.Click+=(_,_)=>CopyMessage(source,icon);
        button.PointerExited+=(_,_)=>icon.Glyph="\uE8C8";
        button.LostFocus+=(_,_)=>icon.Glyph="\uE8C8";
        return button;
    }
    private FrameworkElement CodeBlockView(string language,string visible,string source)
    {
        var card=(Border)((DataTemplate)Surface.Resources["ReportCodeTemplate"]).LoadContent();
        var header=(Grid)card.FindName("BlockHeader");
        ((TextBlock)card.FindName("BlockLanguage")).Text=language.ToLowerInvariant() switch
            {""=>"코드","text" or "plaintext" or "txt"=>"텍스트",_=>language};
        ((TextBlock)card.FindName("BlockContent")).Text=visible;
        var copy=ReportCopyButton("블록 복사","블록 복사","CopyReportBlock",source);
        Grid.SetColumn(copy,1);header.Children.Add(copy);
        return card;
    }
    private FrameworkElement WithReportCopy(FrameworkElement content,string source,bool approval=false)
    {
        if(string.IsNullOrEmpty(source))return content;
        var panel=new StackPanel{Spacing=4};
        panel.Children.Add(content);
        var copy=approval?ReportCopyButton("승인 이유 복사","승인 이유 복사","CopyApprovalReason",source):ReportCopyButton("응답 복사","응답 전문 복사","CopyReport",source);
        copy.HorizontalAlignment=HorizontalAlignment.Left;
        panel.Children.Add(copy);
        return panel;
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
        if(current is {Board:not null} manager && (line.PmEventKey!=null || line.Kind=="작업 완료"))
        {
            var completion=new StackPanel();
            completion.Tag=line;

            if(line.PmReplyTo is {} parent && manager.Messages.FindLast(m=>m.PmEventKey==parent) is {} original)
            {
                var label="↳ "+original.Kind+" · "+original.Text;
                var quote=SmallButton(label,()=>{
                    pendingScrollKey=parent;pendingTop=56;QueueTranscriptScroll();
                });
                quote.MaxWidth=double.PositiveInfinity;
                quote.HorizontalAlignment=HorizontalAlignment.Stretch;
                quote.HorizontalContentAlignment=HorizontalAlignment.Left;
                quote.Content=new TextBlock{Text=label,TextWrapping=TextWrapping.Wrap};
                AutomationProperties.SetName(quote,label);
                AutomationProperties.SetAutomationId(quote,"PmReplyQuote");
                ToolTipService.SetToolTip(quote,"원래 보고로 이동");
                completion.Children.Add(quote);
            }
            completion.Children.Add(Text(line.Text,14));
            LinkPmReport(completion,manager,line.Text,line.PmSessionIds??[],false,line.PmSourceTitle);
            if(line.PmOriginalRequest is {} originalRequest)
            {
                var content=new StackPanel{Spacing=6};
                content.Children.Add(Text(originalRequest.Worker+" · "+originalRequest.Kind+" · "+originalRequest.Scope,13));
                content.Children.Add(Text(originalRequest.Directory,13));
                content.Children.Add(Text(originalRequest.Details,13));
                completion.Children.Add(new Expander{Header="원래 승인 요청",Content=content,HorizontalAlignment=HorizontalAlignment.Stretch});
            }
            var reason=line.ApprovalReason;
            if(reason==null && line.PmActorRole!=null && line.PmOriginalRequest!=null)
            {
                var prefix=line.PmSourceTitle+" · ";
                reason=line.Text.StartsWith(prefix,StringComparison.Ordinal)?line.Text[prefix.Length..]:line.Text;
            }
            return MessageShell(line,line.Kind=="작업 완료"?"완료":line.Kind,WithReportCopy(completion,reason??"",reason!=null));

        }
        if(TranscriptPresentation.IsRuntimeOutcome(line))
        {
            var notice=TranscriptPresentation.FormatRuntimeNotice(line);
            var banner=(Border)((DataTemplate)Surface.Resources["RuntimeNoticeTemplate"]).LoadContent();
            var content=(StackPanel)banner.Child;

            content.Children.Add(Text(notice.Message,14));
            if(current is {} chat && CanResume(chat,line))
            {
                var resume=new Button{Content="작업 재개",HorizontalAlignment=HorizontalAlignment.Left};
                resume.Click+=async (_,_)=>{
                    if(!CanResume(chat,line))return;
                    resume.IsEnabled=false;resume.Content="재개 중…";
                    await Send(line);
                };
                content.Children.Add(resume);
            }
            if(notice.RawDetail!=null)content.Children.Add(SmallButton("원인 상세 보기",()=>ShowDetail(0,request,line)));
            return MessageShell(line,notice.Title,banner);
        }
        if(line.Kind=="통합 결과")
        {
            return SmallButton("통합 결과 보기",()=>ShowDetail(0,request,line));
        }
        bool decision=TranscriptPresentation.IsCoordinatorDecision(line);
        bool steering=line.Kind is "진행 중 지시" or "지시 전달 보류";
        var tile=new StackPanel{Spacing=4};
        string kind=line.WorkerTitle==null || steering?TranscriptPresentation.DisplayKind(line):line.WorkerTitle+" · "+TranscriptPresentation.DisplayKind(line);
        string publicText=steering?TranscriptPresentation.FormatSteering(line).Summary:line.Text;
        if(line.Author=="실행기" && line.Kind=="승인 처리")
        {
            var receipt=Text(publicText,14);
            AutomationProperties.SetName(receipt,publicText);
            AutomationProperties.SetAutomationId(receipt,"PmApprovalReceipt");
            tile.Children.Add(receipt);
            return MessageShell(line,kind,WithReportCopy(tile,publicText));
        }
        var report=new ReportText(string.IsNullOrWhiteSpace(publicText) && line.Files?.Length>0?"첨부 파일":publicText,current?.Project);
        string value=report.Plain;
        var fold=decision?new ReportText.Fold(value.Length,value.Length,value.Length):report.Collapsed(line.Kind,line.Notification?.Question);
        var body=new StackPanel{Spacing=8};
        void RenderBody(bool full)
        {
            var prose=report.Render(body,full?new(value.Length,value.Length,value.Length):fold,14,CodeBlockView,OpenReportLink);
            if(current is {Board:not null} pm)
                LinkPmReport(body,pm,line.Text,line.PmSessionIds??[],line.Kind=="PM 확인 필요" || !string.IsNullOrWhiteSpace(line.Notification?.Question),line.PmSourceTitle,prose);
        }
        RenderBody(expanded.Contains(line));
        if(value.Length>0)tile.Children.Add(body);
        if(fold.HeadEnd<fold.TailStart)
        {
            var toggle=new Button{Content="보고 전문 펼치기",Padding=new(6,2,6,2),FontSize=12};
            void Update(){bool full=expanded.Contains(line);RenderBody(full);toggle.Content=full?"전문 접기":"보고 전문 펼치기";}
            toggle.Click+=(_,_)=>{if(!expanded.Remove(line))expanded.Add(line);Update();};
            if(expanded.Contains(line))toggle.Content="전문 접기";
            tile.Children.Add(toggle);
        }
        if(line.Files!=null)foreach(var file in line.Files)tile.Children.Add(SmallButton(file.Name,()=>Preview(file,false)));
        if(line.Assignment!=null || line.Workers is {Length:>0} || steering)
            tile.Children.Add(SmallButton(line.Workers is {Length:>0} jobs?$"작업 상세 · {jobs.Length}개 세션":"위임 지시와 실행 기록",()=>
                ShowDetail(line.IsReviewReport?1:0,request,line)));
        return MessageShell(line,kind,WithReportCopy(tile,line.ApprovalReason??publicText,line.ApprovalReason!=null));
    }
    private readonly List<(ChatLine Line,TextBlock Absolute,TextBlock Relative)> messageTimes=new();

    private StackPanel MessageTime(ChatLine line)
    {
        var panel=new StackPanel{Orientation=Orientation.Horizontal,Spacing=4};
        var absolute=Text("",12,true);
        var relative=Text("",12);
        relative.Opacity=.65;
        panel.Children.Add(absolute);panel.Children.Add(relative);
        var stamp=line.Time.ToLocalTime().ToString("yyyy.MM.dd HH:mm:ss");
        ToolTipService.SetToolTip(panel,line.ReportUpdatedAt is {} update?$"작성 {stamp}\n갱신 {update.ToLocalTime():yyyy.MM.dd HH:mm:ss}":stamp);
        messageTimes.Add((line,absolute,relative));
        return panel;
    }

    private void RefreshMessageTimes()
    {
        messageClock.Stop();
        if(closing || messageTimes.Count==0)return;
        var now=DateTimeOffset.Now;
        var next=(DateTimeOffset)now.LocalDateTime.Date.AddDays(1);
        foreach(var (line,absolute,relative) in messageTimes)
        {
            var time=line.Time;
            var local=time.ToLocalTime();
            int days=(now.Date-local.Date).Days;
            string label=days switch
            {
                0=>local.ToString("HH:mm"),
                1=>"어제 "+local.ToString("HH:mm"),
                _=>local.ToString(local.Year==now.Year?"MM.dd HH:mm":"yyyy.MM.dd HH:mm")
            };
            if(absolute.Text!=label)absolute.Text=label;
            if(line.ReportUpdatedAt is {} updated)
            {
                var edited=updated.ToLocalTime();
                relative.Text="("+edited.ToString(edited.Date==local.Date?"HH:mm":"yyyy.MM.dd HH:mm")+" 갱신)";
                relative.Foreground=(Brush)Application.Current.Resources[line.PmUnread?"StudioAccent":"TextFillColorSecondaryBrush"];
                relative.Opacity=line.PmUnread?1:.8;
                continue;
            }
            int minutes=(int)Math.Floor((now-time).TotalMinutes);
            string age=minutes switch {0=>"· 방금",>0 and <60=>$"· {minutes}분 전",_=>""};
            if(relative.Text!=age)relative.Text=age;
            relative.Visibility=ToVisibility(age.Length!=0);
            var change=minutes<0?time:minutes<60?time.AddMinutes(minutes+1):next;
            if(change<next)next=change;
        }
        messageClock.Interval=TimeSpan.FromMilliseconds(Math.Max(30,(next-DateTimeOffset.Now).TotalMilliseconds));
        messageClock.Start();
    }

    private void AddRecipients(StackPanel body, ChatLine line)
    {
        if(current is not {} chat)return;
        IEnumerable<ChatRecipient> recipients=[];
        if(chat.MentionsUser(line))
        {
            var mention=Text("@사용자",13,true);
            mention.Foreground=(Brush)Application.Current.Resources["UserMentionBrush"];
            body.Children.Add(mention);return;
        }
        if(line.Recipient!=null)recipients=[line.Recipient];
        else if(line.Kind.StartsWith("위임"))
        {
            var jobs=line.Workers??chat.Messages.SelectMany(m=>m.Run?.Attempts??[]).Where(j=>j.Id==line.AssignedWorkerId).Take(1).ToArray();
            recipients=jobs.Select(j=>new ChatRecipient("워커",chat.Id,j.Title,j.Id));
        }
        else if(TranscriptPresentation.IsWorkerReport(line))recipients=[new(chat.Board==null?"세션 리더":"프로젝트 PM",chat.Id,chat.Title)];
        else if(line.PmEventKey!=null && line.PmApprovalPending)recipients=[new("프로젝트 PM",chat.Id,chat.Title)];
        else if(TranscriptPresentation.IsCoordinatorOutcome(line) && chat.Messages.TakeWhile(m=>!ReferenceEquals(m,line)).LastOrDefault(m=>m.IsRequest || m.InputId!=null)?.PmActorRole=="프로젝트 PM" && ManagerOf(chat) is {} pm)
            recipients=[new("프로젝트 PM",pm.Id,pm.Title)];
        foreach(var recipient in recipients.Distinct())
        {
            var target=chats.FirstOrDefault(c=>c.Id==recipient.ChatId);
            var title=recipient.WorkerId==null?target?.Title:target?.Messages.SelectMany(m=>(m.Workers??[]).Concat(m.Run?.Attempts??[])).FirstOrDefault(j=>j.Id==recipient.WorkerId)?.Title;
            var label=(recipient with {Title=title??recipient.Title}).Prefix;
            var link=new HyperlinkButton{Content=label,Padding=new(0),MinHeight=0,HorizontalAlignment=HorizontalAlignment.Left,IsEnabled=target!=null};
            link.Click+=(_,_)=>{
                if(target==null)return;
                if(target!=current || target.Board!=null && pmPage!=PmPage.Chat)Switch(target);
                if(recipient.WorkerId is not {} id)return;
                var assignment=target.Messages.LastOrDefault(m=>m.Workers?.Any(j=>j.Id==id)==true || m.AssignedWorkerId==id);
                var report=target.Messages.LastOrDefault(m=>m.WorkerId==id && TranscriptPresentation.IsWorkerReport(m));
                var selected=report??assignment;
                if(selected==null)return;
                var owner=target.Messages.Take(target.Messages.IndexOf(selected)+1).LastOrDefault(m=>m.IsRequest);
                ShowDetail(0,owner,selected,id);
            };
            body.Children.Add(link);
        }
    }

    private FrameworkElement MessageShell(ChatLine line,string kind,FrameworkElement content)
    {
        bool runtime=line.Author is "실행기" or "Orche";
        var actor=runtime?"Orche":line.Model?.Name??line.Author;
        var role=line.PmActorRole??(current?.Board!=null && line.Model!=null?"프로젝트 PM":null);
        bool worker=TranscriptPresentation.IsWorkerReport(line);
        role??=worker?"워커":"세션 리더";
        var heading=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10,Opacity=.82};
        heading.Children.Add(Text(actor,12,true));
        heading.Children.Add(Text(kind,12,true));
        heading.Children.Add(MessageTime(line));
        var copyable=new StackPanel{Spacing=4};
        copyable.Children.Add(heading);
        AddRecipients(copyable,line);
        copyable.Children.Add(content);
        var row=new Grid{ColumnSpacing=8,Padding=new(3,2,4,2)};
        row.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        row.ColumnDefinitions.Add(new(){Width=new(1,GridUnitType.Star)});
        FrameworkElement avatar;
        if(runtime)avatar=new Image{Source=new BitmapImage(new Uri("ms-appx:///Assets/Orche.png"))};
        else if(SpeakerLogo(line.Model,line.Author,worker) is {} logo)
            avatar=new Viewbox{Child=new ContentPresenter{Content=actor,ContentTemplate=logo,Width=16,Height=16}};
        else avatar=new FontIcon{Glyph="\uE77B",FontSize=23};
        AutomationProperties.SetAccessibilityView(avatar,Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        row.Children.Add(SpeakerAvatar(avatar,runtime?null:role));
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
        var selected=selectedWorker!=null && messages.Any(m=>ReferenceEquals(m,selectedWorker))?selectedWorker:
            messages.LastOrDefault(m=>m.Assignment!=null || m.Kind=="작업 보고");
        if(selected!=null)
        {
            if(ReferenceEquals(selected,selectedWorker) && detailWorkerId!=null && selected.Workers?.FirstOrDefault(j=>j.Id==detailWorkerId) is {} job)
                selected=selected with {Workers=[job],Assignment=job.Task,WorkerTitle=job.Title};
            Details.Children.Add(Text(selected.Author+" · "+(selected.WorkerTitle??selected.Kind),15,true));
            var steering=selected.Kind is "진행 중 지시" or "지시 전달 보류" ? TranscriptPresentation.FormatSteering(selected) : null;
            bool workerReport=TranscriptPresentation.IsWorkerReport(selected);
            if(workerReport)
            {
                Details.Children.Add(FoldReport(selected.Kind=="작업 실패"?"실패 보고 전문":"보고 전문",selected.Text,true));
                if(selected.Checks is {Length:>0})Details.Children.Add(SmallButton("검증 근거 열기",()=>ShowDetail(1,inspectedRequest,selected)));
                foreach(var file in selected.Files??[])Details.Children.Add(SmallButton(file.Name,()=>Preview(file,false)));
            }
            if(steering?.WorkerPrompt is {} prompt)Details.Children.Add(Fold("작업자 지시",prompt,true));
            else if(selected.Assignment!=null)Details.Children.Add(Fold("위임 지시",selected.Assignment,!workerReport));
            if(selected.Workers is {Length:>0})
                Details.Children.Add(new ItemsControl{ItemsSource=selected.Workers,ItemTemplate=(DataTemplate)Surface.Resources["ParallelWorkerTemplate"]});
            if(steering!=null)Details.Children.Add(FoldReport("공개 요약",steering.Summary,true));
            else if(!workerReport)Details.Children.Add(FoldReport("원문",selected.Text,true));
            if(selected.SessionId!=null)Details.Children.Add(Fold("세션 ID",selected.SessionId));
        }
        else if(messages.LastOrDefault() is {Kind:"직접 답변"})
            Details.Children.Add(Text("지휘 모델이 직접 답변했습니다.",13));
        else Details.Children.Add(Text("이 요청에 위임 기록이 아직 없습니다.",13));
        Details.Children.Add(Text("실행 기록",13,true));
        foreach(var m in messages)
        {
            if(TranscriptPresentation.CanOpenInDetails(m))Details.Children.Add(SmallButton($"{m.Time:HH:mm}  {m.Author} · {m.WorkerTitle??m.Kind}",()=>ShowDetail(0,inspectedRequest,m)));
            else Details.Children.Add(Text($"{m.Time:HH:mm}  {m.Author} · {m.Kind}",12));
        }
    }
    private static Expander Fold(string label,string content,bool open=false)=>new(){
        Header=label,Content=Text(content,13),IsExpanded=open,HorizontalAlignment=HorizontalAlignment.Stretch,
        HorizontalContentAlignment=HorizontalAlignment.Stretch};
    private async void OpenReportLink(Uri destination)
    {
        try
        {
            if(!destination.IsFile)
            {
                if(!await Windows.System.Launcher.LaunchUriAsync(destination))Notify("링크를 열 수 없습니다.");
                return;
            }
            string path=destination.LocalPath;
            if(Directory.Exists(path))
            {
                var folder=await Windows.Storage.StorageFolder.GetFolderFromPathAsync(path);
                if(!await Windows.System.Launcher.LaunchFolderAsync(folder))Notify("폴더를 열 수 없습니다.");
                return;
            }
            var file=await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var options=new Windows.System.FolderLauncherOptions();
            options.ItemsToSelect.Add(file);
            if(!await Windows.System.Launcher.LaunchFolderAsync(await file.GetParentAsync(),options))Notify("파일 위치를 열 수 없습니다.");
        }
        catch(Exception ex){Notify("링크를 열 수 없습니다. "+ex.Message);}
    }
    private Expander FoldReport(string label,string source,bool open)
    {
        var report=new ReportText(source,current?.Project);
        var body=new StackPanel{Spacing=8};
        int length=report.Plain.Length;
        report.Render(body,new(length,length,length),13,CodeBlockView,OpenReportLink);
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
            fold.Expanding+=(_,_)=>{if(fold.Content==null)fold.Content=PatchView(file.Path,file.Patch,current?.Project);};
            Details.Children.Add(fold);
            if(ReferenceEquals(file,set.Files[0]))fold.IsExpanded=true;
        }
        if(!set.Files.Any(f=>f.Kind=="Git"))Details.Children.Add(Fold("비교 범위","첫 수정 직전과 마지막 수정 직후의 작업 폴더를 비교합니다. 같은 시간의 외부 편집도 포함될 수 있습니다. 512 KiB 이하 파일은 내용 해시로, 더 큰 파일은 크기와 수정 시각으로 비교합니다. 본문은 메모리 한도 안에서 보존합니다. 버전 관리 폴더, node_modules, Unity 캐시와 연결 경로는 제외합니다."));
    }
    private sealed record DiffRow(string Text,int? Old,int? New)
    {
        public override string ToString()=>New.HasValue?$"L{New}  {Text}":Old.HasValue?$"이전 L{Old}  {Text}":Text;
    }
    private FrameworkElement PatchView(string path,string patch,string? project,Action? close=null)
    {
        var rows=new List<DiffRow>();
        int old=0,next=0;bool hunk=false;
        foreach(var line in patch.ReplaceLineEndings("\n").Split('\n'))
        {
            if(line.StartsWith("@@ "))
            {
                var m=System.Text.RegularExpressions.Regex.Match(line,@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@");
                hunk=m.Success && int.TryParse(m.Groups[1].Value,out old) && int.TryParse(m.Groups[2].Value,out next);
            }
            int? before=null,after=null;
            if(hunk && line.Length>0)
            {
                if(line[0] is '-' or ' ')before=old++;
                if(line[0] is '+' or ' ')after=next++;
            }
            rows.Add(new(line,before,after));
        }
        var list=new ListView{ItemsSource=rows,SelectionMode=ListViewSelectionMode.Extended,MaxHeight=360,FontFamily=new FontFamily("Cascadia Mono, Consolas"),FontSize=12};
        list.ContainerContentChanging+=(_,e)=>{
            if(e.InRecycleQueue || e.Item is not DiffRow row)return;
            e.ItemContainer.Background=row.New.HasValue && !row.Old.HasValue?new SolidColorBrush(Color.FromArgb(48,39,165,96)):
                row.Old.HasValue && !row.New.HasValue?new SolidColorBrush(Color.FromArgb(48,212,77,65)):null;
        };
        var panel=new StackPanel{Spacing=4};panel.Children.Add(list);
        var attach=SmallButton("선택한 줄로 질문",()=>{
            if(current==null || !StringComparer.OrdinalIgnoreCase.Equals(current.Project,project))return;
            var selected=list.SelectedItems.Cast<DiffRow>().ToHashSet(ReferenceEqualityComparer.Instance);
            var lines=rows.Where(r=>selected.Contains(r) && (r.New.HasValue || r.Old.HasValue));
            Composer.Text=(Composer.Text.TrimEnd()+"\n\n"+path+"\n"+string.Join("\n",lines)+"\n").TrimStart();
            close?.Invoke();DispatcherQueue.TryEnqueue(()=>{Composer.Focus(FocusState.Programmatic);Composer.SelectionStart=Composer.Text.Length;});
        });
        attach.IsEnabled=false;
        list.SelectionChanged+=(_,_)=>attach.IsEnabled=current!=null && StringComparer.OrdinalIgnoreCase.Equals(current.Project,project) && list.SelectedItems.Cast<DiffRow>().Any(r=>r.Old.HasValue || r.New.HasValue);
        panel.Children.Add(attach);return panel;
    }
}
