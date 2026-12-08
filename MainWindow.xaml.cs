using LocalWorkbench.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace LocalWorkbench;

public sealed partial class MainWindow : Window
{
    private readonly ConversationStore store;
    private readonly List<Conversation> chats;
    private readonly CollectionViewSource threadGroups=new(){IsSourceGrouped=true};
    private readonly Dictionary<Conversation,SidebarEntry> sidebarEntries=new();
    private sealed class ChatRun(Conversation chat)
    {
        public CancellationTokenSource Cancellation { get; }=new();
        public RunControl Control { get; }=new();
        public System.Collections.ObjectModel.ObservableCollection<string> History { get; }=new();
        public RunActivity? Activity { get; set; }
        public Conversation Chat { get; }=chat;
        public string Thought { get; set; }="";
        public string Preview { get; set; }="";
        public System.Collections.ObjectModel.ObservableCollection<CoordinatorProgress> Notes {get;}=new();
        public long ActivityReceived { get; set; }
        public bool UserStopped {get;set;}

        public void Stop(){Thought=Preview="";Control.Stop();Cancellation.Cancel();}
    }
    private Conversation? current;
    private long chatSelectionVersion, previewRequest;
    private readonly Dictionary<Conversation,ChatRun> runs=new();
    private ChatRun? CurrentRun=>current==null?null:runs.GetValueOrDefault(current);
    private readonly HashSet<Conversation> importingFiles=new();
    private bool painting, closing;
    private bool exitRequested;
    private bool composingText, compositionEnterDown, enterCommittedComposition;
    private int composerFocusVersion;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer draftTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer activityTimer, messageClock;
    private ChatLine? selectedWorker, inspectedRequest;
    private int detailMode;
    private bool detailsOpen, sidebarOpen=true, ready, followLatest=true, populatingTurns;
    private readonly HashSet<ChatLine> expanded=new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ChatLine> expandedProgress=new(ReferenceEqualityComparer.Instance);
    private readonly CancellationTokenSource progressLifetime=new();
    private static bool Blank(Conversation c)=>c.Board==null && !c.TitleManuallySet && c.Messages.Count==0 && c.Draft.Length==0 && c.DraftFiles.Count==0;
    private static DateTimeOffset Activity(Conversation c)=>c.Messages.LastOrDefault()?.Time??c.CreatedAt;
    private static string PName(string p) => new DirectoryInfo(p).Name;
    private static Visibility ToVisibility(bool show) => show?Visibility.Visible:Visibility.Collapsed;

    public MainWindow()
    {
        InitializeComponent();
        messageClock=DispatcherQueue.CreateTimer();
        messageClock.IsRepeating=false;
        messageClock.Tick+=(_,_)=>RefreshMessageTimes();
        panTimer=DispatcherQueue.CreateTimer();
        panTimer.Interval=TimeSpan.FromMilliseconds(16);
        panTimer.Tick+=(_,_)=>ScrollPan();
        Surface.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler(PanPressed),true);
        ChatScroll.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty,(_,_)=>QueueTranscriptScroll());
        ChatScroll.ViewChanged+=TranscriptViewChanged;
        ChatScroll.SizeChanged+=(_,_)=>{QueueTranscriptScroll();RefreshIndexAfterLayout();};
        MessageIndex.ItemsSource=indexMarks;
        ExtendsContentIntoTitleBar=true;
        SetTitleBar(DragRegion);
        Surface.ActualThemeChanged+=(_,_)=>UpdateCaptionTheme();
        UpdateCaptionTheme();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory,"Assets","Orche.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1240,820));
        var data=Environment.GetEnvironmentVariable("NEON_WORKBENCH_STATE");
        store=new ConversationStore(string.IsNullOrWhiteSpace(data)?ConversationStore.DefaultDirectory:data);
        // Isolated UI tests exercise the same timer with a shorter interval.
        if(!string.Equals(store.DirectoryPath,ConversationStore.DefaultDirectory,StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(Environment.GetEnvironmentVariable("ORCHE_TEST_QUOTA_INTERVAL_SECONDS"),out int seconds) && seconds>0)
            quotaInterval=TimeSpan.FromSeconds(seconds);
        foreach(var provider in Enum.GetValues<QuotaProvider>())
            if(store.LoadQuota(provider) is {} snapshot)quotaSnapshots[provider]=snapshot;
        preferredSidebarWidth=store.LoadSidebarWidth();
        chats=store.Load();
        var interrupted=chats.Where(c=>c.Status.EndsWith("중",StringComparison.Ordinal) || (c.Status=="중단됨" && LastRunMessage(c)?.Kind is not ("복구" or "중지"))).ToArray();
        foreach(var chat in interrupted)
        {
            chat.EndOpenWorkers("중단됨","앱 종료 전에 최종 결과가 도착하지 않았습니다.");
            chat.Status="중단됨";
            chat.UnreadResultTag=NewResultTag();
            chat.Messages.Add(new("실행기","복구","이전 실행이 종료됐습니다. 작업 공간의 변경을 확인한 후 이어서 요청하세요."){PmUnread=true});
            store.Save(chat);
        }
        draftTimer=DispatcherQueue.CreateTimer();draftTimer.Interval=TimeSpan.FromMilliseconds(450);
        activityTimer=DispatcherQueue.CreateTimer();activityTimer.Interval=TimeSpan.FromSeconds(1);
        quotaTimer=DispatcherQueue.CreateTimer();
        quotaTimer.IsRepeating=false;
        quotaTimer.Tick+=async (_,_)=>{
            if(!closing && Surface.IsLoaded && AppWindow.IsVisible)await RefreshQuotas();
        };
        AppWindow.Changed+=(_,e)=>{if(e.DidVisibilityChange)ScheduleQuota();};
        activityTimer.Tick+=(_,_)=>UpdateLiveActivity();
        draftTimer.IsRepeating=false;draftTimer.Tick+=(_,_)=>{if(current!=null)store.Save(current);};
        Composer.TextCompositionStarted+=(_,_)=>composingText=true;
        Composer.TextCompositionEnded+=(_,_)=>ComposerCompositionEnded();
        Composer.PreviewKeyUp+=(_,e)=>{if(IsEnter(e))enterCommittedComposition=false;};
        Composer.LostFocus+=(_,_)=>{
            composingText=compositionEnterDown=enterCommittedComposition=false;
            composerFocusVersion++;
        };
        Composer.Paste+=PasteText;
        Composer.PreviewKeyDown+=ComposerEnter;
        Composer.AddHandler(UIElement.KeyDownEvent,new KeyEventHandler(InputKey),true);
        Surface.PreviewKeyDown+=WindowShortcut;
        Activated+=(_,e)=>{if(e.WindowActivationState==WindowActivationState.Deactivated){StopPan();HideIndexCard();}else {RefreshMessageTimes();QueueTranscriptScroll();}};
        Closed+=OnClosed;
        ready=true;
        ChatScroll.SizeChanged+=(_,_)=>QueueTranscriptScroll();
        Surface.Loaded+=(_,_)=>{LayoutPanels();QueueTranscriptScroll();ScheduleQuota();RecoverPmBoards();foreach(var child in interrupted.Where(c=>c.Board==null))FinishPmTask(child);StartPmClock();};
        WorkspaceGrid.SizeChanged+=(_,_)=>LayoutPanels();
        var args=Environment.GetCommandLineArgs();
        int i=Array.IndexOf(args,"--project");
        if(i>=0 && i+1<args.Length && Directory.Exists(args[i+1])) OpenPath(args[i+1]);
        else Switch(chats.FirstOrDefault(c=>!c.Archived));
    }
    private void UpdateCaptionTheme()
    {
        AppWindow.TitleBar.PreferredTheme=Surface.ActualTheme==ElementTheme.Light
            ? Microsoft.UI.Windowing.TitleBarTheme.Light
            : Microsoft.UI.Windowing.TitleBarTheme.Dark;
    }
    internal void ExitFromTray()
    {
        if(exitRequested)return;
        exitRequested=true;
        if(runs.Count==0){Close();return;}
        AppWindow.Hide();
        foreach(var run in runs.Values.ToArray())run.Stop();
    }
    internal bool ExitRequested => exitRequested;
    internal bool CanClose => exitRequested && runs.Count==0;
    private void OnClosed(object sender,WindowEventArgs e)
    {
        StopPan();
        closing=true;messageClock.Stop();pmClock?.Stop();progressLifetime.Cancel();quotaTimer.Stop();quotaRequest?.Cancel();draftTimer.Stop();activityTimer.Stop();
        if(current!=null)store.Save(current);
        foreach(var (chat,run) in runs.ToArray())
        {
            chat.Status="중단됨";chat.EndOpenWorkers("중단됨","앱이 종료됐습니다.");store.Save(chat);
            run.Stop();
        }
        if(runs.Count==0)store.Dispose();
    }
    private async void OpenProject(object sender,RoutedEventArgs e)
    {
        try
        {
            var folder=await PickProjectFolder();
            if(folder!=null)OpenPath(folder.Path);
        }
        catch(Exception ex){Notify(ex.Message);}
    }
    private async Task<StorageFolder?> PickProjectFolder(string? commitLabel=null)
    {
        var chooser=new FolderPicker();
        chooser.FileTypeFilter.Add("*");
        if(commitLabel!=null)chooser.CommitButtonText=commitLabel;
        InitializeWithWindow.Initialize(chooser,WindowNative.GetWindowHandle(this));
        return await chooser.PickSingleFolderAsync();
    }
    private void OpenSessionMenu(object sender,RightTappedRoutedEventArgs args)
    {
        if(sender is not FrameworkElement {DataContext:SidebarEntry} row)return;
        args.Handled=true;
        ((MenuFlyout)ThreadList.Resources["SessionMenu"]).ShowAt(row,args.GetPosition(row));
    }
    private void TitleMenuOpening(object sender,object args)
    {
        var menu=(MenuFlyout)sender;
        var chat=((menu.Target as ListViewItem)?.Content as SidebarEntry ?? menu.Target?.DataContext as SidebarEntry)?.Chat;
        foreach(MenuFlyoutItem item in menu.Items)item.Tag=chat;
        ((MenuFlyoutItem)menu.Items[1]).Text=chat?.Pinned==true?"고정 해제":"대화 고정";
        ((MenuFlyoutItem)menu.Items[2]).Text=chat?.Archived==true?"복원":"보관";
        ((MenuFlyoutItem)menu.Items[2]).IsEnabled=chat!=null && chat.Board==null && !runs.ContainsKey(chat) && FindPmTask(chat)?.Task.State is null or PmState.Done;
    }
    private async void RenameFromMenu(object sender,RoutedEventArgs args)
    {
        if(sender is MenuFlyoutItem {Tag:Conversation c})await RenameChat(c);
    }
    private async Task RenameChat(Conversation c)
    {
        if(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Surface.XamlRoot).Any(p=>p.Child is ContentDialog))return;
        var field=new TextBox{Text=c.Title,MaxLength=150,PlaceholderText="세션 제목"};
        AutomationProperties.SetName(field,"세션 제목");
        var dialog=new ContentDialog{Title="세션 제목 변경",XamlRoot=Surface.XamlRoot,Content=field,
            PrimaryButtonText="저장",CloseButtonText="취소",DefaultButton=ContentDialogButton.Primary};
        field.TextChanged+=(_,_)=>dialog.IsPrimaryButtonEnabled=!string.IsNullOrWhiteSpace(field.Text);
        dialog.Opened+=(_,_)=>{field.Focus(FocusState.Programmatic);field.SelectAll();};
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
        c.Title=field.Text.Trim();c.TitleManuallySet=true;
        store.Save(c);DrawList();if(c==current)UpdateProjectHeading();
    }
    private async Task Suggest(Conversation c,bool title,string question,ChatLine? answer)
    {
        if(!title && (c.Draft.Length!=0 || c.DraftFiles.Count!=0))return;
        var revision=c.DraftRevision;
        string? text=await ComposerSuggestion.Generate(store.DirectoryPath,title,question,answer?.Text,progressLifetime.Token);
        if(closing || exitRequested || text==null)return;
        if(title){if(c.TitleManuallySet)return;c.Title=text;}
        else {if(c.DraftRevision!=revision || runs.ContainsKey(c) || !ReferenceEquals(answer,c.Messages.LastOrDefault()))return;c.SuggestedQuestion=text;}
        store.Save(c);DrawList();if(c==current){UpdateProjectHeading();Controls();}
    }
    private string? VisibleSuggestion => CurrentRun==null && current is {Draft.Length:0,DraftFiles.Count:0}
        ? current.SuggestedQuestion : null;
    private bool ProjectIsRunning(string project)=>runs.Keys.Any(c=>StringComparer.OrdinalIgnoreCase.Equals(c.Project,project));
    private void ProjectMenuOpening(object sender,object args)
    {
        var menu=(MenuFlyout)sender;
        var item=(MenuFlyoutItem)menu.Items[0];
        var project=menu.Target?.Tag as string;
        ((MenuFlyoutItem)menu.Items[1]).Tag=project;((MenuFlyoutItem)menu.Items[2]).Tag=project;
        item.Tag=project;
        item.IsEnabled=project!=null && !ProjectIsRunning(project);
        ToolTipService.SetToolTip(item,item.IsEnabled?null:"작업이 끝나면 폴더를 다시 연결할 수 있습니다.");
    }
    private async void ShowHandoffNotes(object sender,RoutedEventArgs args)
    {
        if(sender is not FrameworkElement {Tag:string project})return;
        var panel=new StackPanel{Spacing=10};
        void Refresh()
        {
            panel.Children.Clear();
            foreach(var note in store.Notes(project,includeOld:true))
            {
                string status=DateTimeOffset.FromUnixTimeSeconds(note.Updated)<DateTimeOffset.UtcNow.AddDays(-14)?" · 보관됨":"";
                panel.Children.Add(Text((note.Scope=="global"?"전역":"프로젝트")+" · "+note.Id+status,12,true));
                panel.Children.Add(Text(note.Text));
                panel.Children.Add(SmallButton("삭제",()=>{
                    var error=store.EditNotes(project,"user",[new(note.Scope,note.Id,"delete",note.Version)]);
                    Refresh();if(error!=null)panel.Children.Insert(0,Text(error));
                }));
            }
            if(panel.Children.Count==0)panel.Children.Add(Text("저장된 인계 노트가 없습니다."));
        }
        Refresh();
        await new ContentDialog{Title="인계 노트",Content=new ScrollViewer{Content=panel,MaxHeight=420},
            CloseButtonText="닫기",XamlRoot=Surface.XamlRoot}.ShowAsync();
    }
    private async void ReconnectProjectClicked(object sender,RoutedEventArgs e)
    {
        if(sender is FrameworkElement {Tag:string project})await ReconnectProjectFolder(project);
    }
    private async Task ReconnectProjectFolder(string project)
    {
        if(ProjectIsRunning(project))return;
        try
        {
            var folder=await PickProjectFolder("다시 연결");
            if(folder==null || closing)return;
            if(ProjectIsRunning(project)){Notify("작업이 끝나면 폴더를 다시 연결할 수 있습니다.");return;}
            bool updateCurrent=StringComparer.OrdinalIgnoreCase.Equals(current?.Project,project);
            int count=store.ReconnectProject(chats,project,folder.Path);
            if(count==0)return;
            DrawList();
            if(updateCurrent)DrawCurrent();
            if(chats.FirstOrDefault(c=>c.Board!=null && StringComparer.OrdinalIgnoreCase.Equals(c.Project,folder.Path)) is {} pm)Pump(pm);
            Notify($"{PName(folder.Path)} 폴더에 대화 {count}개를 다시 연결했습니다.");
        }
        catch(Exception ex){if(!closing)Notify(ex.Message);}
    }
    private void OpenPath(string path)
    {
        path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        ArchiveView.IsChecked=false;SearchBox.Text="";
        var c=chats.Where(x=>!x.Archived && StringComparer.OrdinalIgnoreCase.Equals(x.Project,path)).OrderByDescending(Activity).FirstOrDefault();
        if(c==null){c=new(){Project=path};chats.Insert(0,c);store.Save(c);}
        Switch(c);
    }
    private void OpenDraft(string project)
    {
        ArchiveView.IsChecked=false;SearchBox.Text="";
        var chat=chats.FirstOrDefault(c=>StringComparer.OrdinalIgnoreCase.Equals(c.Project,project) && !c.Archived && Blank(c));
        if(chat==null){chat=new(){Project=project};chats.Insert(0,chat);store.Save(chat);}
        Switch(chat);
        Composer.Focus(FocusState.Programmatic);
    }
    private void Switch(Conversation? c,string? reportKey=null)
    {
        HideIndexCard();
        StopPan();
        if(current!=null)store.Save(current);
        if(!ReferenceEquals(current,c)){chatSelectionVersion++;pmPage=PmPage.Chat;}
        pmDetailSession=null;
        HideMentions();
        current=c;selectedWorker=null;inspectedRequest=null;expanded.Clear();expandedProgress.Clear();workerFolds.Clear();
        BeginTranscriptVisit(c,reportKey);
        lastTranscriptOffset=0;
        jumpTarget=null;
        followLatest=true;detailMode=0;detailsOpen=false;
        Footer.Visibility=Visibility.Collapsed;
        painting=true;
        try{Composer.Text=c?.Draft??"";WritePermission.IsChecked=c?.AllowFileEdits??true;}finally{painting=false;}
        if(ActivityFlyout.IsOpen)ActivityFlyout.Hide();
        LayoutPanels();DrawList();DrawCurrent();
        QueueTranscriptScroll();
    }
    private void SearchChanged(object sender,TextChangedEventArgs e){if(ready)DrawList();}
    private static string Since(DateTimeOffset time)
    {
        var age=DateTimeOffset.Now-time;
        if(age.TotalMinutes<1)return "방금";
        if(age.TotalMinutes<60)return $"{(int)age.TotalMinutes}분 전";
        if(age.TotalDays<1)return $"{(int)age.TotalHours}시간 전";
        return time.ToLocalTime().ToString("MM.dd");
    }
    private void DrawList()
    {
        painting=true;
        try
        {
            var groups=new List<SidebarGroup>();
            SidebarEntry? selection=null;
            var query=SearchBox.Text.Trim();
            foreach(var group in chats.Where(c=>c.Archived==(ArchiveView.IsChecked==true)).OrderByDescending(c=>c.Pinned).ThenByDescending(Activity).GroupBy(c=>c.Project,StringComparer.OrdinalIgnoreCase))
            {
                var blank=group.FirstOrDefault(c=>c==current && Blank(c))??group.FirstOrDefault(Blank);
                var rows=new SidebarGroup(group.Key);
                foreach(var chat in group)
                {
                    if(Blank(chat) && chat!=blank)continue;
                    if(query.Length>0 && !chat.Title.Contains(query,StringComparison.OrdinalIgnoreCase) &&
                        !chat.Project.Contains(query,StringComparison.OrdinalIgnoreCase))continue;
                    if(!sidebarEntries.TryGetValue(chat,out var row))sidebarEntries[chat]=row=new(chat);
                    row.Update((chat.Pinned?"고정 · ":"")+(pendingPermissions.Any(p=>p.Chat==chat)?"승인 대기":chat.Status)+" · "+Since(Activity(chat)),chat==current,runs.ContainsKey(chat));
                    rows.Add(row);if(chat==current)selection=row;
                }
                if(rows.Count>0)groups.Add(rows);
            }
            if(threadGroups.Source is not List<SidebarGroup> old || old.Count!=groups.Count ||
                !old.Zip(groups).All(pair=>pair.First.Project==pair.Second.Project && pair.First.SequenceEqual(pair.Second)))
            {
                threadGroups.Source=groups;
                ThreadList.ItemsSource=threadGroups.View;
            }
            ThreadList.SelectedItem=selection;
            DrawPmBoard();
            PmBadgeChanged?.Invoke();
            SearchEmpty.Visibility=ToVisibility(groups.Count==0 && query.Length>0);
        }
        finally{painting=false;}
    }
    private void SelectChat(object sender,SelectionChangedEventArgs e)
    {
        if(!painting && ThreadList.SelectedItem is SidebarEntry entry && entry.Chat!=current)Switch(entry.Chat);
    }
    private void NewProjectChat(object sender,RoutedEventArgs e)
    {
        if(sender is FrameworkElement {Tag:string project})OpenDraft(project);
    }
    private void EditDraft(object sender,TextChangedEventArgs e)
    {
        if(painting || current==null)return;
        if(current.DraftRecipient is {} target && !Composer.Text.StartsWith(target.Prefix+" ",StringComparison.Ordinal))current.DraftRecipient=null;
        current.DraftRevision++;
        if(Composer.Text.Length>0)current.SuggestedQuestion=null;
        current.Draft=Composer.Text;draftTimer.Stop();draftTimer.Start();Controls();QueueMentions();
    }
    private void Controls()
    {
        bool has=current!=null, importing=has && importingFiles.Contains(current!);
        var run=CurrentRun;
        Composer.IsEnabled=has;AttachButton.IsEnabled=has&&!importing;
        SendButton.IsEnabled=has&&!importing&&!exitRequested && run?.Cancellation.IsCancellationRequested!=true && (!string.IsNullOrWhiteSpace(current!.Draft)||current.DraftFiles.Count>0);
        Composer.PlaceholderText=VisibleSuggestion??(run!=null?"지휘 모델에게 질문하거나 작업 방향을 알려주세요":"작업을 요청하거나 결과에 이어서 질문하세요");
        StopButton.Visibility=ToVisibility(run!=null);
        WritePermission.IsEnabled=ModelButton.IsEnabled=has && run==null;
        DrawApprovals();UpdateLiveActivity();
    }
    private static string Elapsed(long start)
    {
        var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(start);
        return $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }
    private void ShowActivity(ChatRun run,RunActivity update)
    {
        if(!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(()=>ShowActivity(run,update));
            return;
        }
        if(closing || run.Cancellation.IsCancellationRequested ||
            !runs.TryGetValue(run.Chat,out var active) || !ReferenceEquals(active,run))return;
        if(update.ProgressNote is {} progressNote && !run.Notes.Contains(progressNote))run.Notes.Add(progressNote);
        if(run.History.Count==0 || run.Activity?.Stage!=update.Stage || run.Activity.Detail!=update.Detail)
        {
            if(run.History.Count>=10)run.History.RemoveAt(0);
            run.History.Add(DateTime.Now.ToString("HH:mm:ss")+"   "+update.Detail);
        }
        var detailChanged=run.Activity?.Detail!=update.Detail;
        run.Activity=update;
        if(detailChanged && current?.Board!=null)DrawPmBoard();
        run.ActivityReceived=System.Diagnostics.Stopwatch.GetTimestamp();
        if(update.WorkerStage)run.Thought="";
        else if(update.ProgressNote?.ReadableText is {Length:>0} readable)run.Thought=readable;
        run.Preview=update.Preview??"";
        if(update.ProgressNote is { Translating:false, Failed:false } note)
            _=LocalizeProgress(run.Chat,note);
        if(run==CurrentRun)UpdateLivePreview();
    }
    private async Task LocalizeProgress(Conversation chat,CoordinatorProgress note)
    {
        void RefreshLive()
        {
            if(!closing && runs.TryGetValue(chat,out var run) && ReferenceEquals(run.Activity?.ProgressNote,note))
            {
                if(note.ReadableText.Length>0)run.Thought=note.ReadableText;
                if(run==CurrentRun)UpdateLivePreview();
            }
        }
        await note.LocalizeAsync(store.DirectoryPath,()=>{
            if(closing)return;
            if(!note.IsStreaming)store.Save(chat);
            RefreshLive();
        },progressLifetime.Token);
        RefreshLive();
    }
    private void UpdateLivePreview()
    {
        UpdateLiveActivity();
        RefreshMessageIndexHoverCardIfVisible();
    }
    private void GoToWorker(object sender,RoutedEventArgs e)
    {
        activeWorkerCard?.StartBringIntoView(new BringIntoViewOptions{VerticalAlignmentRatio=0});
    }
    private void UpdateLiveActivity()
    {
        var run=CurrentRun;
        var activity=run?.Activity;
        if(ActivityItems.ItemsSource!=run?.History)ActivityItems.ItemsSource=run?.History;
        if(ProgressItems.ItemsSource!=run?.Notes)ProgressItems.ItemsSource=run?.Notes;
        bool visible=!closing && activity!=null;
        bool inView=false;
        if(activeWorkerCard is {IsLoaded:true, ActualHeight:>0} card)
        {
            var top=card.TransformToVisual(ChatScroll).TransformPoint(new Windows.Foundation.Point()).Y;
            inView=top+Math.Min(card.ActualHeight,42)>0 && top<ChatScroll.ViewportHeight;
        }
        JumpToWorker.Visibility=ToVisibility(activeWorkerCard!=null && !inView);
        LiveActivityBar.Visibility=ToVisibility(visible);
        LiveRing.IsActive=visible;
        if(!visible)
        {
            activityTimer.Stop();
            if(ActivityFlyout.IsOpen)ActivityFlyout.Hide();
            return;
        }
        if(!activityTimer.IsRunning)activityTimer.Start();
        bool stopping=run!.Cancellation.IsCancellationRequested;
        string role=activity!.WorkerStage?"워커":run.Chat.Board!=null?"프로젝트 PM":"세션 리더";
        if(LiveRole.Tag as string!=role){LiveRole.Tag=role;LiveRole.Content=RoleMark(role);}
        LiveRole.Visibility=ToVisibility(!stopping);
        var logo=stopping?null:SpeakerLogo(activity.Speaker,"",activity.WorkerStage);
        if(LiveLogo.ContentTemplate!=logo)LiveLogo.ContentTemplate=logo;
        LiveLogo.Visibility=ToVisibility(logo!=null);
        LiveStage.Text=stopping?"중지 처리 중":run.Preview.Length>0?$"{activity!.Speaker?.Name??"지휘 모델"} · 작성 중":activity!.Stage;
        if(!stopping && run.Preview.Length==0 && !activity.WorkerStage && activity.Detail=="작업 보고 전달")LiveStage.Text=activity.Speaker?.Name+" · 워커 보고 검토 중";
        var detail=run.Preview.Length>0?run.Preview:run.Thought;
        if(detail.Length==0 && activity!.WorkerStage)detail=activity.Detail;
        int lastParagraph=detail.LastIndexOf("\n\n",StringComparison.Ordinal);
        LiveDetail.Text=stopping?"실행을 정리하고 있습니다":lastParagraph<0?detail:detail[(lastParagraph+2)..];
        LiveDetail.Visibility=ToVisibility(LiveDetail.Text.Length>0);
        FullPreview.Text=run.Preview;
        DraftHeading.Visibility=FullPreview.Visibility=ToVisibility(run.Preview.Length>0);
        NotesHeading.Visibility=ProgressItems.Visibility=ToVisibility(run.Notes.Count>0);
        var since=System.Diagnostics.Stopwatch.GetElapsedTime(run.ActivityReceived);
        LiveTime.Text="경과 "+Elapsed(activity!.Started)+(since.TotalSeconds>=15?" · 최근 갱신 "+Elapsed(run.ActivityReceived)+" 전":"");
    }
    private static TextBlock Text(string value,double size=14,bool strong=false) => new(){
        Text=value,FontSize=size,FontWeight=strong?FontWeights.SemiBold:FontWeights.Normal,
        IsTextSelectionEnabled=true,TextWrapping=TextWrapping.Wrap};
    private static Button SmallButton(string label,Action click)
    {
        var b=new Button{Content=label,Style=(Style)Application.Current.Resources["SubtleButtonStyle"],
            Padding=new Thickness(7,3,7,3),FontSize=13,MaxWidth=280};
        b.Click+=(_,_)=>click();return b;
    }
    private async void SendRequest(object sender,RoutedEventArgs e)=>await Send();
    private static ChatLine? LastRunMessage(Conversation chat)=>chat.Messages.LastOrDefault(m=>m.Kind is not ("세션 지시" or "세션 재개" or "승인 처리" or "일회성 진척 보고"));
    private bool CanResume(Conversation chat,ChatLine line)=>current==chat && !closing && !exitRequested && !runs.ContainsKey(chat) &&
        chat.Status is ("중지됨" or "중단됨") && line.Author=="실행기" && line.Kind is ("중지" or "복구") &&
        ReferenceEquals(LastRunMessage(chat),line) && chat.Messages.Any(m=>m.IsRequest);
    private async Task Send(ChatLine? resumeFrom=null, Conversation? scheduled=null, PmTask? assignment=null,bool namedResume=false,string? recoveryInstruction=null,string? userInstruction=null,Attachment[]? userFiles=null,bool userResume=false,ChatRecipient? recipient=null)
    {
        var c=scheduled??current;
        if(c==null || closing || exitRequested)return;
        if(scheduled==null && resumeFrom==null && c.DraftRecipient is {} selected && Composer.Text.StartsWith(selected.Prefix+" ",StringComparison.Ordinal))
        {await SendMention(c,selected);return;}
        bool direct=scheduled==null || recipient!=null && assignment==null;
        bool preserveTargetDraft=recipient!=null;
        bool resume=namedResume || resumeFrom!=null || (userInstruction==null && assignment!=null && c.Messages.Any(m=>m.IsRequest));
        if(resumeFrom!=null?!CanResume(c,resumeFrom):scheduled==null && importingFiles.Contains(c))return;
        var prompt=userInstruction??(resume?recoveryInstruction??assignment?.RecoveryInstruction??(c.Status=="완료"?"이 대화에서 남은 작업을 이어서 진행해 주세요. 완료한 작업은 반복하지 말고 남은 일이 없으면 알려주세요.":"중단된 작업을 이어서 진행해 주세요."):assignment?.Prompt??Composer.Text);
        if(userInstruction==null && !resume && assignment?.RecoveryInstruction is {Length:>0} firstDispatchInstruction)
            prompt+="\n\n재개 지시:\n"+firstDispatchInstruction;
        var files=userInstruction!=null?userFiles??[]:resume?Array.Empty<Attachment>():assignment?.Files??c.DraftFiles.ToArray();
        if(string.IsNullOrWhiteSpace(prompt) && files.Length==0)return;
        if(direct)c.AutomaticRecoveryUsed=false;
        bool recovering=recoveryInstruction!=null || assignment?.RecoveryInstruction!=null;
        if(assignment!=null)assignment.RecoveryInstruction=null;
        if(!resume && direct && files.Length==0)
        {
            string? receipt=DecidePmApprovals(c,prompt);
            string kind="승인 처리";
            if(receipt==null && SessionNames.ResumeCommand(prompt) is {Length:>0} sessionName)
            {
                receipt=ResumeProjectSession(c,sessionName);kind="세션 재개";
            }
            if(receipt!=null)
            {
                c.Messages.Add(new("나","세션 지시",prompt){Recipient=recipient});
                c.Messages.Add(new("실행기",kind,receipt));
                if(!preserveTargetDraft){c.Draft="";c.SuggestedQuestion=null;painting=true;Composer.Text="";painting=false;}store.Save(c);DrawList();DrawCurrent();
                return;
            }
        }
        if(runs.TryGetValue(c,out var run))
        {
            if(run.Cancellation.IsCancellationRequested)return;
            if(!run.Control.Post(prompt,files,u=>{
                c.Messages.Add(new("나","추가 지시",prompt,Files:files){Recipient=recipient,InputId=u.Id,RunId=c.Messages.LastOrDefault(m=>m.IsRequest)?.RunId});
                if(!preserveTargetDraft){c.Draft="";c.DraftFiles.Clear();}store.Save(c);
            }))return;
            run.Thought=run.Preview="";UpdateLivePreview();
            if(!preserveTargetDraft && current==c){painting=true;Composer.Text="";painting=false;}DrawCurrent();return;
        }
        if(direct && FindPmTask(c) is {} managed)
        {
            var task=managed.Task;
            if(!resume)
            {
                if(recipient!=null)task.UserRecipient=recipient;
                task.UserInstruction=task.UserInstruction==null?prompt:task.UserInstruction+"\n\n"+prompt;
                task.UserFiles=task.UserFiles.Concat(files).DistinctBy(f=>f.Path,StringComparer.OrdinalIgnoreCase).ToArray();
            }
            var previousState=task.State;
            managed.Manager.Board!.Resume(task);
            if(previousState!=task.State)QueueResumeReply(managed.Manager,task,c);
            store.Save(managed.Manager);
            if(!resume && !preserveTargetDraft)
            {
                c.Draft="";c.DraftFiles.Clear();c.SuggestedQuestion=null;store.Save(c);
                painting=true;Composer.Text="";painting=false;
            }
            Pump(managed.Manager);DrawCurrent();
            if(task.State==PmState.Queued)Notify("대기열에 등록했습니다. 차례가 되면 이 세션에서 이어갑니다.");
            return;
        }
        if(c.Board==null && ManagerOf(c) is {} supervisor && supervisor.Board!.Watch.Incidents.Remove(c.Id))
            store.Save(supervisor);
        var resumeManager=c.Board==null?ManagerOf(c):null;
        bool waited=assignment?.WaitedForSlot==true;
        if(assignment!=null)assignment.WaitedForSlot=false;
        bool resumingByUser=userResume || resumeFrom!=null ||
            ((direct || userInstruction!=null) && IsStoppedSession(c));
        var parent=assignment?.ResumeReplyTo??(resumingByUser && resumeManager!=null?StoppedReport(resumeManager,c):null);
        if(!recovering || parent!=null || c.PmRunKey==null)c.PmRunKey=Guid.NewGuid().ToString("N");
        if(!resume && userInstruction==null)c.Draft=prompt;
        bool first=c.Messages.Count==0 && !c.TitleManuallySet;
        c.SuggestedQuestion=null;
        if(c==current){HideMentions();ArchiveView.IsChecked=false;}c.Archived=false;run=new(c);var runLeader=c.Coordinator;run.Control.PermissionResolved=(q,a)=>ReportPermissionDecision(c,q,a,runLeader);run.Control.AskPermission=(q,ct)=>RequestApproval(c,q,ct);runs.Add(c,run);
        if(parent!=null && resumeManager!=null)
        {
            if(assignment!=null)assignment.ResumeReplyTo=null;
            store.Save(c);
            ReportChild(resumeManager,c,parent+"/resume","작업 재개","사용자의 요청으로 실행을 시작했습니다.",replyTo:parent,unread:waited);
        }
        if(parent==null && resumeManager!=null && (waited || resumingByUser))
            ReportChild(resumeManager,c,RunReportKey(c)+"/start",waited?"작업 시작":"작업 재개",waited?"대기하던 작업이 실행을 시작했습니다.":"사용자의 요청으로 실행을 시작했습니다.",unread:waited);
        if(assignment!=null && resumeManager!=null)store.Save(resumeManager);
        if(c==current){draftTimer.Stop();Controls();selectedWorker=null;followLatest=true;Footer.Visibility=Visibility.Collapsed;}
        // Clear only the submitted draft; new text typed while the run is active stays with its conversation.
        if(!resume && userInstruction==null && c==current){painting=true;Composer.Text="";painting=false;}
        try
        {
            int observedMessages=c.Messages.Count;
            void Changed(Conversation t)
            {
                if(!DispatcherQueue.HasThreadAccess){DispatcherQueue.TryEnqueue(()=>Changed(t));return;}
                if(closing || run.Cancellation.IsCancellationRequested ||
                    !runs.TryGetValue(run.Chat,out var active) || !ReferenceEquals(active,run))return;
                bool outside=t!=current || !IsForeground || !followTranscriptEnd || t.Board!=null && pmPage!=PmPage.Chat;
                foreach(var line in t.Messages.Skip(observedMessages))
                {
                    if(line.Author=="나" || TranscriptPresentation.IsWorkerReport(line) || line.PmEventKey!=null)continue;
                    bool mirrored=t.Board==null && (line.PmSourceMessageKey!=null || TranscriptPresentation.IsOutcome(line));
                    if(!outside && !mirrored)continue;
                    if(!mirrored && line.Model!=t.Coordinator && !TranscriptPresentation.IsRuntimeOutcome(line))continue;
                    line.PmUnread=true;t.UnreadResultTag??=NewResultTag();
                }
                if(t.Board!=null && t.Messages.Skip(observedMessages).Any(m=>m.PmUnread))PmBadgeChanged?.Invoke();
                observedMessages=t.Messages.Count;
                store.Save(t);DrawList();if(t==current)DrawCurrent();
            }
            if(first)_=Suggest(c,true,string.IsNullOrWhiteSpace(prompt)?string.Join(", ",files.Select(f=>f.Name)):prompt,null);
            await new WorkbenchRunner(ReadApiKey).Run(c,prompt,files,c.AllowFileEdits,store.DirectoryPath,Changed,run.Cancellation.Token,update=>ShowActivity(run,update),run.Control,resume,projectOverview:()=>ProjectOverview(c),resumeSession:(q,instruction)=>ResumeProjectSession(c,q,instruction,byUser:false),reportTargetExists:id=>ProjectSessions(c).Any(s=>s.Id==id && s.Id!=c.Id),preserveDraft:userInstruction!=null,recipient:recipient??(assignment!=null?new("세션 리더",c.Id,c.Title):null),assigningPm:assignment!=null && userInstruction==null?resumeManager?.Coordinator:null);
        }
        catch(Exception ex)
        {
            if(!closing)
            {
                c.Status="실패";c.Messages.Add(new("실행기","오류",ex.Message));store.Save(c);
                if(c==current){Notify(ex.Message);painting=true;Composer.Text=c.Draft;painting=false;}
            }
        }
        finally
        {
            bool background=false;
            if(!closing && !exitRequested && !run.Cancellation.IsCancellationRequested && (c.Status is ("완료" or "실패" or "미해결") || c.Messages.LastOrDefault()?.Kind=="크레딧 소진"))
            {
                background=!IsForeground;
                if(background || c!=current || !followTranscriptEnd || c.Board!=null && pmPage!=PmPage.Chat || c.Messages.LastOrDefault() is {} last && !last.SourceRead && !SourceVisible(c,last))
                {
                    c.UnreadResultTag??=NewResultTag();
                    if(c.Messages.LastOrDefault() is {} result)result.PmUnread=true;
                }
            }
            if(!closing)store.Save(c);
            run.Thought=run.Preview="";run.Control.Stop();runs.Remove(c);run.Cancellation.Dispose();
            if(!closing){FinishPmTask(c,run.UserStopped);UpdateLivePreview();}
            if(closing){if(runs.Count==0)store.Dispose();}
            else if(exitRequested){if(runs.Count==0)Close();}
            else
            {
                DrawList();if(c==current)DrawCurrent();
                if(background && c.Board!=null && c.Messages.LastOrDefault() is {} pmResult &&
                    (pmResult.PmAttention || pmResult.Kind=="권한 확인 필요" || pmResult.Kind=="미해결 보고" && pmResult.Notification?.Question is {Length:>0} || pmResult.Kind=="크레딧 소진"))BackgroundResult?.Invoke(c);
                if(c.Messages.LastOrDefault() is {} answer && TranscriptPresentation.IsCoordinatorOutcome(answer) && c.Status is ("완료" or "미해결"))
                    _=Suggest(c,false,c.Messages.LastOrDefault(m=>m.Author=="나")?.Text??prompt,answer);
            }
        }
    }
    private void StopRun(object sender,RoutedEventArgs e){if(CurrentRun is {} run){run.UserStopped=true;run.Stop();}Controls();UpdateLivePreview();}
    private void Notify(string message){Footer.Text=message;Footer.Visibility=Visibility.Visible;}

    internal event Action<Conversation>? BackgroundResult;
    internal event Action<string>? ResultRead;
    private static string NewResultTag()=>Guid.NewGuid().ToString("N")[..16];
    private bool IsForeground=>AppWindow.IsVisible && App.IsForegroundWindow(WindowNative.GetWindowHandle(this));
    private void ReadVisibleResult()
    {
        if(closing || !ready || !Surface.IsLoaded || current?.UnreadResultTag is not string tag || !IsForeground)return;
        if(pendingScrollKey!=null || current.Board!=null && pmPage!=PmPage.Chat)return;
        bool tracked=current.Messages.Any(m=>m.PmUnread);
        if(tracked)
        {
            bool changed=false;
            foreach(var view in Transcript.Children.OfType<FrameworkElement>())
            {
                if(view.Tag is not ChatLine {PmUnread:true} line || view.ActualHeight<=0)continue;
                double top=view.TransformToVisual(ChatScroll).TransformPoint(new Windows.Foundation.Point()).Y;
                if(top>=ChatScroll.ActualHeight || top+view.ActualHeight<=0)continue;
                line.PmUnread=false;changed=true;
                ReadMirroredReports(current,[line]);
                ResultRead?.Invoke(TrayIcon.AlertTag(current.Id,line.NavigationKey));
            }
            if(changed){store.Save(current);RefreshMessageTimes();DrawList();UpdateLatestButton();}
            if(current.Messages.Any(m=>m.PmUnread))return;
        }
        if(!tracked && (!followTranscriptEnd || ChatScroll.ScrollableHeight-ChatScroll.VerticalOffset>EndTolerance))return;
        current.UnreadResultTag=null;
        store.Save(current);
        DrawList();
        ResultRead?.Invoke(tag);
    }
    internal void OpenResult(string chatId,string? reportKey=null)
    {
        if(exitRequested || chats.FirstOrDefault(c=>c.Id==chatId) is not {} chat)return;
        ArchiveView.IsChecked=chat.Archived;SearchBox.Text="";pmPage=PmPage.Chat;
        Switch(chat,reportKey);
    }
    private void PermissionChanged(object sender,RoutedEventArgs e)
    {
        var toggle=(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)sender;
        if(!painting && current!=null && CurrentRun==null){current.AllowFileEdits=toggle.IsChecked==true;store.Save(current);}
        toggle.Content=toggle.IsChecked==true?"파일 수정 허용":"파일 읽기 전용";
        ToolTipService.SetToolTip(toggle,toggle.IsChecked==true
            ?"작업 모델이 프로젝트 파일을 수정할 수 있습니다. 조사와 검증은 읽기 전용으로 실행합니다.\n권한 선택 · Ctrl+Shift+A"
            :"이 설정에서는 작업 모델이 프로젝트 파일을 읽을 수만 있습니다.\n권한 선택 · Ctrl+Shift+A");
    }
    private async void PickFiles(object sender,RoutedEventArgs e)
    {
        if(current==null || importingFiles.Contains(current))return;
        var target=current;
        try
        {
            var picker=new FileOpenPicker();picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker,WindowNative.GetWindowHandle(this));
            await Import(target,await picker.PickMultipleFilesAsync());
        }
        catch(Exception ex){Notify(ex.Message);}
    }
    private void DragFiles(object sender,DragEventArgs e)
    {
        e.AcceptedOperation=current!=null&&!importingFiles.Contains(current)&&e.DataView.Contains(StandardDataFormats.StorageItems)?DataPackageOperation.Copy:DataPackageOperation.None;
    }
    private async void DropFiles(object sender,DragEventArgs e)
    {
        if(current==null||importingFiles.Contains(current)||!e.DataView.Contains(StandardDataFormats.StorageItems))return;
        var target=current;var deferral=e.GetDeferral();
        try{await Import(target,(await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>());}
        catch(Exception ex){Notify(ex.Message);}finally{deferral.Complete();}
    }
    private static bool KeyDown(VirtualKey key)=>
        (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)&Windows.UI.Core.CoreVirtualKeyStates.Down)!=0;

    private static bool IsEnter(KeyRoutedEventArgs e)=>
        e.Key==VirtualKey.Enter || e.OriginalKey==VirtualKey.Enter || e.KeyStatus.ScanCode==0x1c;

    private void ComposerCompositionEnded()
    {
        composingText=false;
        bool committedWithEnter=compositionEnterDown || KeyDown(VirtualKey.Enter);
        compositionEnterDown=false;
        if(!committedWithEnter || KeyDown(VirtualKey.Shift) || KeyDown(VirtualKey.Menu) || enterCommittedComposition)return;
        // The IME can finish before WinUI routes Enter, or consume the key itself.
        enterCommittedComposition=true;
        if(System.Windows.Forms.InputLanguage.CurrentInputLanguage.Culture.TwoLetterISOLanguageName!="ko")return;
        long selection=chatSelectionVersion;
        int focus=composerFocusVersion;
        DispatcherQueue.TryEnqueue(async ()=>{
            if(selection==chatSelectionVersion && focus==composerFocusVersion && Composer.Text.Length>0)
                await Send();
        });
    }

    private async void ComposerEnter(object sender,KeyRoutedEventArgs e)
    {
        if(IsEnter(e))
        {
            if(KeyDown(VirtualKey.Shift) || KeyDown(VirtualKey.Menu))return;
            if(enterCommittedComposition){e.Handled=true;return;}
            if(composingText){compositionEnterDown=true;return;}
        }
        if(!composingText && MentionKey(e))return;
        if(e.Key!=VirtualKey.Enter || e.OriginalKey!=VirtualKey.Enter || composingText ||
            KeyDown(VirtualKey.Shift) || KeyDown(VirtualKey.Menu))return;

        e.Handled=true;
        if(e.KeyStatus.WasKeyDown)return;
        if(Composer.Text.Length==0 && VisibleSuggestion is {Length:>0} suggestion)
        {
            Composer.Text=suggestion;
            Composer.Select(suggestion.Length,0);
            return;
        }
        await Send();
    }

    private async void PasteText(object sender,TextControlPasteEventArgs e)
    {
        if(current is not {} target)return;
        try
        {
            var data=Clipboard.GetContent();
            if(!data.Contains(StandardDataFormats.Text) || data.Contains(StandardDataFormats.Bitmap) ||
                data.Contains(StandardDataFormats.StorageItems))return;
            // Decide before the native paste event returns so short pastes retain selection and undo.
            var text=System.Windows.Forms.Clipboard.GetText();
            if(!TextAttachment.ShouldAttach(text))return;
            e.Handled=true;
            if(!importingFiles.Add(target)){Notify("첨부를 저장하는 중입니다. 잠시 후 다시 붙여넣으세요.");return;}
            Controls();
            try
            {
                using var input=new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
                await SaveAttachment(target,"붙여넣은 텍스트.txt",input);
            }
            finally{importingFiles.Remove(target);Controls();}
        }
        catch(Exception ex){Notify(ex.Message);}
    }

    private async void InputKey(object sender,KeyRoutedEventArgs e)
    {
        if(e.Key!=VirtualKey.V || !KeyDown(VirtualKey.Control) || current==null || importingFiles.Contains(current))return;
        var target=current;
        try
        {
            var data=Clipboard.GetContent();
            if(data.Contains(StandardDataFormats.StorageItems))
            {e.Handled=true;await Import(target,(await data.GetStorageItemsAsync()).OfType<StorageFile>());}
            else if(data.Contains(StandardDataFormats.Bitmap))
            {
                e.Handled=true;importingFiles.Add(target);Controls();
                try
                {
                    using var stream=await (await data.GetBitmapAsync()).OpenReadAsync();
                    var decoder=await BitmapDecoder.CreateAsync(stream);
                    using var bitmap=await decoder.GetSoftwareBitmapAsync();
                    using var encoded=new Windows.Storage.Streams.InMemoryRandomAccessStream();
                    var encoder=await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId,encoded);
                    encoder.SetSoftwareBitmap(bitmap);await encoder.FlushAsync();encoded.Seek(0);
                    using var input=encoded.AsStreamForRead();
                    await SaveAttachment(target,$"캡처-{DateTime.Now:HHmmss}.png",input);
                }
                finally{importingFiles.Remove(target);Controls();}
            }
        }
        catch(Exception ex){Notify(ex.Message);}
    }
    private async Task Import(Conversation target,IEnumerable<StorageFile> files)
    {
        if(!importingFiles.Add(target))return;Controls();
        try{foreach(var file in files){using var input=await file.OpenStreamForReadAsync();await SaveAttachment(target,file.Name,input);}}
        finally{importingFiles.Remove(target);Controls();}
    }
    private async Task SaveAttachment(Conversation target,string name,Stream input)
    {
        var ext=Path.GetExtension(name).ToLowerInvariant();
        string mime=ext switch{".png"=>"image/png",".jpg" or ".jpeg"=>"image/jpeg",".webp"=>"image/webp",".gif"=>"image/gif",
            ".txt" or ".log" or ".cs" or ".md" or ".json" or ".csv" or ".xml" or ".yaml" or ".yml" or ".py" or ".ts"=>"text/plain",_=>"application/octet-stream"};
        const long limit=24L*1024*1024;
        if(input.CanSeek && input.Length>limit)throw new IOException("첨부는 파일당 24 MB까지 지원합니다.");
        var dir=Path.Combine(store.DirectoryPath,"attachments",target.Id);Directory.CreateDirectory(dir);
        string path=Path.Combine(dir,Guid.NewGuid().ToString("N")+ext);
        try
        {
            await using(var dest=File.Create(path))
            {
                var buffer=new byte[81920];int n;
                while((n=await input.ReadAsync(buffer))>0)
                {if(dest.Length+n>limit)throw new IOException("첨부는 파일당 24 MB까지 지원합니다.");await dest.WriteAsync(buffer.AsMemory(0,n));}
            }
            target.DraftFiles.Add(new(name,path,mime));store.Save(target);
        }
        catch{if(!target.DraftFiles.Any(f=>f.Path==path))File.Delete(path);throw;}
        if(target==current)DrawCurrent();
    }
    private void RemoveDraftAttachment(Conversation chat,Attachment file)
    {
        if(current!=chat || !chat.DraftFiles.Remove(file))return;
        store.Save(chat);
        DrawCurrent();
        try{File.Delete(file.Path);}
        catch(Exception ex){Notify(ex.Message);}
    }

    private async void Preview(Attachment f,bool draft,Action? onOpenFailed=null)
    {
        var originChat=current;
        long version=chatSelectionVersion, request=++previewRequest, transcriptGeneration=thumbnailGeneration;
        if(originChat==null)return;
        bool IsCurrent()=>ReferenceEquals(current,originChat) && version==chatSelectionVersion && request==previewRequest;
        try
        {
            FrameworkElement display;
            if(f.IsImage)
            {
                var source=new BitmapImage();using var stream=await (await StorageFile.GetFileFromPathAsync(f.Path)).OpenReadAsync();
                await source.SetSourceAsync(stream);display=new Image{Source=source,MaxHeight=420,Stretch=Stretch.Uniform};
            }
            else if(f.Mime=="text/plain")
            {
                var text=await File.ReadAllTextAsync(f.Path);
                var page=1;
                var pages=TextAttachment.PageCount(text);
                var body=Text("",13);
                body.IsTextSelectionEnabled=true;
                var scroll=new ScrollViewer{Content=body,MaxHeight=380};
                var panel=new StackPanel{Spacing=6};
                panel.Children.Add(scroll);
                var count=Text("",12);
                var previous=new Button{Content="이전"};
                var next=new Button{Content="다음"};
                void ShowPage()
                {
                    body.Text=TextAttachment.Page(text,page);
                    scroll.ChangeView(null,0,null,true);
                    count.Text=$"{page} / {pages}";
                    previous.IsEnabled=page>1;next.IsEnabled=page<pages;
                }
                if(pages>1)
                {
                    var nav=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
                    previous.Click+=(_,_)=>{page--;ShowPage();};next.Click+=(_,_)=>{page++;ShowPage();};
                    nav.Children.Add(previous);nav.Children.Add(count);nav.Children.Add(next);panel.Children.Add(nav);
                }
                ShowPage();
                display=panel;
            }
            else display=Text(f.Name+" · "+new FileInfo(f.Path).Length+" bytes");
            var dlg=new ContentDialog{XamlRoot=Surface.XamlRoot,Title=f.Name,Content=display,CloseButtonText="닫기",SecondaryButtonText=draft?"첨부 제거":""};
            if(!IsCurrent())return;
            if(await dlg.ShowAsync()==ContentDialogResult.Secondary)RemoveDraftAttachment(originChat,f);
        }
        catch(Exception ex)
        {
            if(!IsCurrent() || (!draft && transcriptGeneration!=thumbnailGeneration))return;
            if(transcriptGeneration==thumbnailGeneration)onOpenFailed?.Invoke();
            Notify(ex.Message);
        }
    }
}
