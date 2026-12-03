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
    private Conversation? current, running;
    private CancellationTokenSource? cancel;
    private RunControl? runControl;
    private bool painting, importing, closing;
    private bool exitRequested;
    private bool composingText,enterCommittedComposition;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer draftTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer activityTimer;
    private readonly System.Collections.ObjectModel.ObservableCollection<string> activityHistory=new();
    private RunActivity? activity;
    private long activityReceived;
    private ChatLine? selectedWorker, inspectedRequest;
    private int detailMode;
    private bool detailsOpen, sidebarOpen=true, ready, followLatest=true, populatingTurns;
    private readonly HashSet<ChatLine> expanded=new(ReferenceEqualityComparer.Instance);
    private static bool Blank(Conversation c)=>c.Messages.Count==0 && c.Draft.Length==0 && c.DraftFiles.Count==0;
    private static DateTimeOffset Activity(Conversation c)=>c.Messages.LastOrDefault()?.Time??c.CreatedAt;
    private static string PName(string p) => new DirectoryInfo(p).Name;
    private static Visibility ToVisibility(bool show) => show?Visibility.Visible:Visibility.Collapsed;

    public MainWindow()
    {
        InitializeComponent();
        panTimer=DispatcherQueue.CreateTimer();
        panTimer.Interval=TimeSpan.FromMilliseconds(16);
        panTimer.Tick+=(_,_)=>ScrollPan();
        Surface.AddHandler(UIElement.PointerPressedEvent,new PointerEventHandler(PanPressed),true);
        ChatScroll.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty,(_,_)=>QueueTranscriptScroll());
        ChatScroll.ViewChanged+=TranscriptViewChanged;
        ChatScroll.SizeChanged+=(_,_)=>QueueTranscriptScroll();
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
        foreach(var chat in chats.Where(c=>c.Status.EndsWith("중",StringComparison.Ordinal)))
        {
            chat.EndOpenWorkers("중단됨","앱 종료 전에 최종 결과가 도착하지 않았습니다.");
            chat.Status="중단됨";
            chat.UnreadResultTag=NewResultTag();
            chat.Messages.Add(new("실행기","복구","이전 실행이 종료됐습니다. 작업 공간의 변경을 확인한 후 이어서 요청하세요."));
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
        ActivityItems.ItemsSource=activityHistory;
        draftTimer.IsRepeating=false;draftTimer.Tick+=(_,_)=>{if(current!=null)store.Save(current);};
        Composer.TextCompositionStarted+=(_,_)=>composingText=true;
        Composer.TextCompositionEnded+=(_,_)=>{
            composingText=false;
            // The Korean IME may commit before WinUI routes the same Enter key down.
            enterCommittedComposition=KeyDown(VirtualKey.Enter);
        };
        Composer.PreviewKeyUp+=(_,e)=>{if(e.Key==VirtualKey.Enter || e.OriginalKey==VirtualKey.Enter)enterCommittedComposition=false;};
        Composer.LostFocus+=(_,_)=>{composingText=false;enterCommittedComposition=false;};
        Composer.PreviewKeyDown+=ComposerEnter;
        Composer.AddHandler(UIElement.KeyDownEvent,new KeyEventHandler(InputKey),true);
        Surface.PreviewKeyDown+=WindowShortcut;
        Activated+=(_,e)=>{if(e.WindowActivationState==WindowActivationState.Deactivated)StopPan();else QueueTranscriptScroll();};
        Closed+=OnClosed;
        ready=true;
        Surface.Loaded+=(_,_)=>{LayoutPanels();ScheduleQuota();};
        WorkspaceGrid.SizeChanged+=(_,_)=>LayoutPanels();
        var args=Environment.GetCommandLineArgs();
        int i=Array.IndexOf(args,"--project");
        if(i>=0 && i+1<args.Length && Directory.Exists(args[i+1])) OpenPath(args[i+1]);
        else Switch(chats.FirstOrDefault());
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
        if(running==null){Close();return;}
        AppWindow.Hide();
        cancel?.Cancel();
    }
    internal bool ExitRequested => exitRequested;
    internal bool CanClose => exitRequested && running==null;
    private void OnClosed(object sender,WindowEventArgs e)
    {
        StopPan();
        closing=true;quotaTimer.Stop();quotaRequest?.Cancel();draftTimer.Stop();activityTimer.Stop();
        if(current!=null)store.Save(current);
        if(running!=null){running.Status="중단됨";running.EndOpenWorkers("중단됨","앱이 종료됐습니다.");store.Save(running);}
        cancel?.Cancel();
        if(running==null)store.Dispose();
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
    private bool ProjectIsRunning(string project)=>StringComparer.OrdinalIgnoreCase.Equals(running?.Project,project);
    private void ProjectMenuOpening(object sender,object args)
    {
        var menu=(MenuFlyout)sender;
        var item=(MenuFlyoutItem)menu.Items[0];
        var project=menu.Target?.Tag as string;
        item.Tag=project;
        item.IsEnabled=project!=null && !ProjectIsRunning(project);
        ToolTipService.SetToolTip(item,item.IsEnabled?null:"작업이 끝나면 폴더를 다시 연결할 수 있습니다.");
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
            if(updateCurrent)UpdateProjectHeading();
            Notify($"{PName(folder.Path)} 폴더에 대화 {count}개를 다시 연결했습니다.");
        }
        catch(Exception ex){if(!closing)Notify(ex.Message);}
    }
    private void OpenPath(string path)
    {
        path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        SearchBox.Text="";
        var c=chats.Where(x=>StringComparer.OrdinalIgnoreCase.Equals(x.Project,path)).OrderByDescending(Activity).FirstOrDefault();
        if(c==null){c=new(){Project=path};chats.Insert(0,c);store.Save(c);}
        Switch(c);
    }
    private void OpenDraft(string project)
    {
        SearchBox.Text="";
        var chat=chats.FirstOrDefault(c=>StringComparer.OrdinalIgnoreCase.Equals(c.Project,project) && Blank(c));
        if(chat==null){chat=new(){Project=project};chats.Insert(0,chat);store.Save(chat);}
        Switch(chat);
        Composer.Focus(FocusState.Programmatic);
    }
    private void Switch(Conversation? c)
    {
        StopPan();
        if(current!=null)store.Save(current);
        current=c;selectedWorker=null;inspectedRequest=null;expanded.Clear();openWorkLogs.Clear();
        followTranscriptEnd=true;lastTranscriptOffset=0;
        jumpTarget=null;
        followLatest=true;detailMode=0;detailsOpen=false;
        Footer.Visibility=Visibility.Collapsed;
        painting=true;
        try{Composer.Text=c?.Draft??"";}finally{painting=false;}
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
            foreach(var group in chats.OrderByDescending(Activity).GroupBy(c=>c.Project,StringComparer.OrdinalIgnoreCase))
            {
                var blank=group.FirstOrDefault(c=>c==current && Blank(c))??group.FirstOrDefault(Blank);
                var rows=new SidebarGroup(group.Key);
                foreach(var chat in group)
                {
                    if(Blank(chat) && chat!=blank)continue;
                    if(query.Length>0 && !chat.Title.Contains(query,StringComparison.OrdinalIgnoreCase) &&
                        !chat.Project.Contains(query,StringComparison.OrdinalIgnoreCase))continue;
                    if(!sidebarEntries.TryGetValue(chat,out var row))sidebarEntries[chat]=row=new(chat);
                    row.Update(chat.Status+" · "+Since(Activity(chat)),chat==current,chat==running);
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
        current.Draft=Composer.Text;draftTimer.Stop();draftTimer.Start();Controls();
    }
    private void Controls()
    {
        bool has=current!=null;
        Composer.IsEnabled=has;AttachButton.IsEnabled=has&&!importing;
        SendButton.IsEnabled=has&&!importing&&(running==null || running==current && cancel?.IsCancellationRequested==false)&&(!string.IsNullOrWhiteSpace(current!.Draft)||current.DraftFiles.Count>0);
        Composer.PlaceholderText=running!=null && current==running?"진행 중인 작업에 지시 추가":"작업을 요청하거나 결과에 이어서 질문하세요";
        StopButton.Visibility=ToVisibility(running!=null&&running==current);
        WritePermission.IsEnabled=running==null;
        ModelButton.IsEnabled=has && running!=current;
        UpdateLiveActivity();
    }
    private static string Elapsed(long start)
    {
        var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(start);
        return $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";
    }
    private void ShowActivity(RunActivity update)
    {
        if(closing || cancel?.IsCancellationRequested==true)return;
        if(activity?.Started!=update.Started)activityHistory.Clear();
        if(activityHistory.Count==0 || activity?.Detail!=update.Detail)
        {
            if(activityHistory.Count>=10)activityHistory.RemoveAt(0);
            activityHistory.Add(Elapsed(update.Started)+"   "+update.Detail);
        }
        activity=update;
        activityReceived=System.Diagnostics.Stopwatch.GetTimestamp();
        UpdateLiveActivity();
    }
    private void UpdateLiveActivity()
    {
        bool visible=!closing && running!=null && running==current && activity!=null;
        LiveActivityBar.Visibility=ToVisibility(visible);
        LiveRing.IsActive=visible;
        if(!visible)
        {
            activityTimer.Stop();
            if(ActivityFlyout.IsOpen)ActivityFlyout.Hide();
            return;
        }
        if(!activityTimer.IsRunning)activityTimer.Start();
        bool stopping=cancel?.IsCancellationRequested==true;
        var logo=stopping?null:SpeakerLogo(activity!.Speaker,"",activity.Speaker==running!.Worker);
        if(LiveLogo.ContentTemplate!=logo)LiveLogo.ContentTemplate=logo;
        LiveLogo.Visibility=ToVisibility(logo!=null);
        LiveStage.Text=stopping?"중지 처리 중":activity!.Stage;
        LiveDetail.Text=stopping?"실행을 정리하고 있습니다":activity!.Detail;
        var since=System.Diagnostics.Stopwatch.GetElapsedTime(activityReceived);
        LiveTime.Text="경과 "+Elapsed(activity!.Started)+(since.TotalSeconds>=15?" · 최근 갱신 "+Elapsed(activityReceived)+" 전":"");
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
    private async Task Send()
    {
        if(current==null || importing || running!=null && current!=running)return;
        var c=current;var prompt=Composer.Text;var files=c.DraftFiles.ToArray();
        if(string.IsNullOrWhiteSpace(prompt) && files.Length==0)return;
        if(running==c)
        {
            if(cancel?.IsCancellationRequested!=false || runControl==null)return;
            if(!runControl.Post(prompt,files,u=>{
                c.Messages.Add(new("나","추가 지시",prompt,Files:files){InputId=u.Id,RunId=c.Messages.LastOrDefault(m=>m.IsRequest)?.RunId});
                c.Draft="";c.DraftFiles.Clear();store.Save(c);
            }))return;
            painting=true;Composer.Text="";painting=false;DrawCurrent();return;
        }
        c.Draft=prompt;
        running=c;cancel=new();runControl=new();draftTimer.Stop();Controls();selectedWorker=null;followLatest=true;Footer.Visibility=Visibility.Collapsed;
        // Clear only the submitted draft; new text typed while the run is active stays with its conversation.
        painting=true;Composer.Text="";painting=false;
        try
        {
            await new WorkbenchRunner().Run(c,prompt,files,WritePermission.IsChecked==true,store.DirectoryPath,t=>{
                if(closing)return;
                bool background=false;
                if(!exitRequested && t.Status is ("완료" or "실패" or "미해결"))
                {
                    background=!IsForeground;
                    if(background || t!=current || !followTranscriptEnd)t.UnreadResultTag=NewResultTag();
                }
                store.Save(t);DrawList();if(t==current)DrawCurrent();
                if(background)BackgroundResult?.Invoke(t);
            },cancel.Token,ShowActivity,runControl);
        }
        catch(Exception ex){if(!closing){Notify(ex.Message);painting=true;Composer.Text=current?.Draft??"";painting=false;}}
        finally
        {
            runControl?.Stop();runControl=null;cancel.Dispose();cancel=null;running=null;activity=null;activityHistory.Clear();activityTimer.Stop();
            if(closing)store.Dispose();
            else if(exitRequested)Close();
            else {DrawList();DrawCurrent();}
        }
    }
    private void StopRun(object sender,RoutedEventArgs e){runControl?.Stop();cancel?.Cancel();Controls();}
    private void Notify(string message){Footer.Text=message;Footer.Visibility=Visibility.Visible;}

    internal event Action<Conversation>? BackgroundResult;
    internal event Action<string>? ResultRead;
    private static string NewResultTag()=>Guid.NewGuid().ToString("N")[..16];
    private bool IsForeground=>AppWindow.IsVisible && App.IsForegroundWindow(WindowNative.GetWindowHandle(this));
    private void ReadVisibleResult()
    {
        if(closing || !ready || !Surface.IsLoaded || current?.UnreadResultTag is not string tag ||
            !followTranscriptEnd || !IsForeground || ChatScroll.ScrollableHeight-ChatScroll.VerticalOffset>EndTolerance)return;
        current.UnreadResultTag=null;
        store.Save(current);
        DrawList();
        ResultRead?.Invoke(tag);
    }
    internal void OpenResult(string chatId)
    {
        if(exitRequested || chats.FirstOrDefault(c=>c.Id==chatId) is not {} chat)return;
        SearchBox.Text="";
        Switch(chat);
    }
    private void PermissionChanged(object sender,RoutedEventArgs e)
    {
        var toggle=(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)sender;
        toggle.Content=toggle.IsChecked==true?"파일 수정 허용":"파일 읽기 전용";
        ToolTipService.SetToolTip(toggle,toggle.IsChecked==true
            ?"작업 모델이 프로젝트 파일을 수정할 수 있습니다. 조사와 검증은 읽기 전용으로 실행합니다.\n권한 선택 · Ctrl+Shift+A"
            :"이 설정에서는 작업 모델이 프로젝트 파일을 읽을 수만 있습니다.\n권한 선택 · Ctrl+Shift+A");
    }
    private async void PickFiles(object sender,RoutedEventArgs e)
    {
        if(current==null || importing)return;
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
        e.AcceptedOperation=current!=null&&!importing&&e.DataView.Contains(StandardDataFormats.StorageItems)?DataPackageOperation.Copy:DataPackageOperation.None;
    }
    private async void DropFiles(object sender,DragEventArgs e)
    {
        if(current==null||importing||!e.DataView.Contains(StandardDataFormats.StorageItems))return;
        var target=current;var deferral=e.GetDeferral();
        try{await Import(target,(await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>());}
        catch(Exception ex){Notify(ex.Message);}finally{deferral.Complete();}
    }
    private static bool KeyDown(VirtualKey key)=>
        (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)&Windows.UI.Core.CoreVirtualKeyStates.Down)!=0;

    private async void ComposerEnter(object sender,KeyRoutedEventArgs e)
    {
        if(e.Key!=VirtualKey.Enter || e.OriginalKey!=VirtualKey.Enter || composingText ||
            KeyDown(VirtualKey.Shift) || KeyDown(VirtualKey.Menu))return;

        e.Handled=true;
        if(!enterCommittedComposition && !e.KeyStatus.WasKeyDown)await Send();
    }

    private async void InputKey(object sender,KeyRoutedEventArgs e)
    {
        if(e.Key!=VirtualKey.V || !KeyDown(VirtualKey.Control) || current==null || importing)return;
        var target=current;
        try
        {
            var data=Clipboard.GetContent();
            if(data.Contains(StandardDataFormats.StorageItems))
            {e.Handled=true;await Import(target,(await data.GetStorageItemsAsync()).OfType<StorageFile>());}
            else if(data.Contains(StandardDataFormats.Bitmap))
            {
                e.Handled=true;importing=true;Controls();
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
                finally{importing=false;Controls();}
            }
        }
        catch(Exception ex){Notify(ex.Message);}
    }
    private async Task Import(Conversation target,IEnumerable<StorageFile> files)
    {
        if(importing)return;importing=true;Controls();
        try{foreach(var file in files){using var input=await file.OpenStreamForReadAsync();await SaveAttachment(target,file.Name,input);}}
        finally{importing=false;Controls();}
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
    private async void Preview(Attachment f,bool draft)
    {
        var target=current;if(target==null)return;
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
                using var reader=File.OpenText(f.Path);var buffer=new char[4096];var n=await reader.ReadBlockAsync(buffer);
                display=new ScrollViewer{Content=Text(new string(buffer,0,n),13),MaxHeight=380};
            }
            else display=Text(f.Name+" · "+new FileInfo(f.Path).Length+" bytes");
            var dlg=new ContentDialog{XamlRoot=Surface.XamlRoot,Title=f.Name,Content=display,CloseButtonText="닫기",SecondaryButtonText=draft?"첨부 제거":""};
            if(await dlg.ShowAsync()==ContentDialogResult.Secondary && target.DraftFiles.Remove(f))
            {store.Save(target);File.Delete(f.Path);DrawCurrent();}
        }
        catch(Exception ex){Notify(ex.Message);}
    }
}
