using LocalWorkbench.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LocalWorkbench;

public sealed class SidebarGroup(string project) : List<SidebarEntry>
{
    public string Project { get; }=project;
    public string Name=>new DirectoryInfo(Project).Name;
    public string NewLabel=>Name+" 새 대화";
}

public sealed class SidebarEntry(Conversation chat) : System.ComponentModel.INotifyPropertyChanged
{
    public Conversation Chat=>chat;
    public string Title { get; private set; }="";
    public string Meta { get; private set; }="";
    public string AccessibleName=>Title+" · "+chat.Status;
    public Visibility Indicator { get; private set; }
    public bool IsRunning { get; private set; }
    public Visibility ActivityVisibility=>IsRunning?Visibility.Visible:Visibility.Collapsed;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public void Update(string meta,bool selected,bool running)
    {
        var indicator=selected?Visibility.Visible:Visibility.Collapsed;
        if(Title==chat.Title && Meta==meta && Indicator==indicator && IsRunning==running)return;
        Title=chat.Title;Meta=meta;Indicator=indicator;IsRunning=running;
        PropertyChanged?.Invoke(this,new(string.Empty));
    }
    public override string ToString()=>AccessibleName;
}

public sealed partial class MainWindow
{
    private ModelList? coordinatorCatalog, workerCatalog;

    private async void ChooseModels(object sender,RoutedEventArgs e)
    {
        var chat=current;
        if(chat==null || chat==running)return;
        var dialog=new ModelPickerDialog(Surface.XamlRoot,chat,store.DirectoryPath,coordinatorCatalog,workerCatalog);
        try
        {
            var result=await dialog.ShowAsync();
            coordinatorCatalog=dialog.CoordinatorCatalog??coordinatorCatalog;
            workerCatalog=dialog.WorkerCatalog??workerCatalog;
            if(result==ContentDialogResult.Primary && !closing && current==chat && running!=chat &&
                dialog.SelectedCoordinator is ModelChoice c && dialog.SelectedWorker is ModelChoice w)
            {
                if(chat.Coordinator.Effort!=null && c.Effort==null)chat.RestoreCoordinatorDefault=true;
                chat.Coordinator=c;chat.Worker=w;chat.UseProviderWorkerDefault=dialog.UseProviderWorkerDefault;
                store.Save(chat);DrawCurrent();
            }
        }
        catch(Exception ex){if(!closing)Notify(ex.Message);}
    }
}
