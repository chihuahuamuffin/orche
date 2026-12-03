using LocalWorkbench.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LocalWorkbench;

public sealed class SidebarGroup(string project) : List<SidebarEntry>
{
    public string Project { get; }=project;
    public string Name=>new DirectoryInfo(Project).Name;
    public string NewLabel=>Name+" 새 대화";
}

public sealed record SidebarEntry(Conversation Chat,string Meta,bool Selected)
{
    public string Title=>Chat.Title;
    public string AccessibleName=>Title+" · "+Chat.Status;
    public Visibility Indicator=>Selected?Visibility.Visible:Visibility.Collapsed;
    public override string ToString()=>AccessibleName;
}

public sealed partial class MainWindow
{
    private ModelList? coordinatorCatalog, workerCatalog;

    private async void ChooseModels(object sender,RoutedEventArgs e)
    {
        var chat=current;
        if(chat==null || chat==running)return;
        using var lifetime=new CancellationTokenSource();
        var panel=new StackPanel{Spacing=12,MinWidth=240,MaxWidth=440};
        var coordinator=new ComboBox{Header="지휘 모델 · Antigravity",HorizontalAlignment=HorizontalAlignment.Stretch};
        var worker=new ComboBox{Header="작업·검증 모델 · Codex",HorizontalAlignment=HorizontalAlignment.Stretch};
        AutomationProperties.SetAutomationId(coordinator,"CoordinatorPicker");
        AutomationProperties.SetAutomationId(worker,"WorkerPicker");
        var status=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=12};
        var refresh=new Button{Content="목록 새로 고침"};
        panel.Children.Add(coordinator);panel.Children.Add(worker);panel.Children.Add(status);panel.Children.Add(refresh);
        var dialog=new ContentDialog{Title="이 대화의 모델",XamlRoot=Surface.XamlRoot,Content=panel,
            PrimaryButtonText="적용",CloseButtonText="취소",DefaultButton=ContentDialogButton.Primary};
        static void Fill(ComboBox box,ModelChoice selected,ModelList? list)
        {
            var choices=list?.Choices.ToList()??[];
            var match=choices.FirstOrDefault(m=>m.Id==selected.Id);
            if(match==null && (list==null || choices.Count==0)){choices.Insert(0,selected);match=selected;}
            box.PlaceholderText=match==null?$"이전 선택 {selected.Name} · 새 모델 선택":"모델 선택";
            box.ItemsSource=choices;box.SelectedItem=match;
        }
        void CanApply()=>dialog.IsPrimaryButtonEnabled=refresh.IsEnabled && coordinator.SelectedItem!=null && worker.SelectedItem!=null;
        coordinator.SelectionChanged+=(_,_)=>CanApply();worker.SelectionChanged+=(_,_)=>CanApply();
        async Task Load(bool force)
        {
            var token=lifetime.Token;
            refresh.IsEnabled=false;
            coordinator.IsEnabled=false;worker.IsEnabled=false;dialog.IsPrimaryButtonEnabled=false;
            status.Text="사용 가능한 모델을 조회하는 중…";
            var chosenCoordinator=coordinator.SelectedItem as ModelChoice??chat.Coordinator;
            var chosenWorker=worker.SelectedItem as ModelChoice??chat.Worker;
            try
            {
                var a=!force && coordinatorCatalog?.Note==null && coordinatorCatalog!=null?Task.FromResult(coordinatorCatalog):ModelCatalog.Load(true,store.DirectoryPath,token);
                var b=!force && workerCatalog?.Note==null && workerCatalog!=null?Task.FromResult(workerCatalog):ModelCatalog.Load(false,store.DirectoryPath,token);
                await Task.WhenAll(a,b);
                if(token.IsCancellationRequested)return;
                coordinatorCatalog=await a;workerCatalog=await b;
                Fill(coordinator,chosenCoordinator,coordinatorCatalog);Fill(worker,chosenWorker,workerCatalog);
                status.Text=string.Join("\n",new[]{coordinatorCatalog.Note==null?null:"Antigravity · "+coordinatorCatalog.Note,
                    workerCatalog.Note==null?null:"Codex · "+workerCatalog.Note}.Where(s=>s!=null));
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(Exception ex){if(!token.IsCancellationRequested)status.Text=ex.Message;}
            finally
            {
                if(!token.IsCancellationRequested)
                {
                    status.Visibility=ToVisibility(status.Text.Length>0);
                    coordinator.IsEnabled=true;worker.IsEnabled=true;refresh.IsEnabled=true;CanApply();
                }
            }
        }
        Fill(coordinator,chat.Coordinator,null);Fill(worker,chat.Worker,null);
        refresh.Click+=async (_,_)=>{status.Visibility=Visibility.Visible;await Load(true);};
        dialog.Opened+=async (_,_)=>await Load(false);
        dialog.Closing+=(_,_)=>lifetime.Cancel();
        try
        {
            if(await dialog.ShowAsync()==ContentDialogResult.Primary && !closing && current==chat && running!=chat &&
                coordinator.SelectedItem is ModelChoice c && worker.SelectedItem is ModelChoice w)
            {
                chat.Coordinator=c;chat.Worker=w;store.Save(chat);DrawCurrent();
            }
        }
        catch(Exception ex){if(!closing)Notify(ex.Message);}
    }
}
