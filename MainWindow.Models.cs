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
    public string AccessibleName=>Title+" · "+chat.Status+(HasUnreadResult?" · "+UnreadLabel:"");
    public Visibility Indicator { get; private set; }
    public bool IsRunning { get; private set; }
    public Visibility ActivityVisibility=>IsRunning?Visibility.Visible:Visibility.Collapsed;
    private bool HasUnreadResult { get; set; }
    private bool mention;
    public string UnreadLabel=>mention?"읽지 않은 내 멘션":"읽지 않은 새 메시지";
    public Visibility MentionVisibility=>mention?Visibility.Visible:Visibility.Collapsed;
    public Visibility DotVisibility=>mention?Visibility.Collapsed:Visibility.Visible;
    public Visibility UnreadVisibility=>HasUnreadResult?Visibility.Visible:Visibility.Collapsed;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public void Update(string meta,bool selected,bool running)
    {
        var indicator=selected?Visibility.Visible:Visibility.Collapsed;
        bool unread=chat.UnreadResultTag!=null;
        bool nextMention=unread && chat.Messages.Any(m=>m.PmUnread && chat.MentionsUser(m));
        if(mention==nextMention && Title==chat.Title && Meta==meta && Indicator==indicator && IsRunning==running && HasUnreadResult==unread)return;
        Title=chat.Title;Meta=meta;Indicator=indicator;IsRunning=running;
        HasUnreadResult=unread;mention=nextMention;
        PropertyChanged?.Invoke(this,new(string.Empty));
    }
    public override string ToString()=>AccessibleName;
}

public sealed partial class MainWindow
{
    private const string KeyResource="Orche.OpenAI";
    private static string? ReadApiKey()
    {
        try { var credential=new Windows.Security.Credentials.PasswordVault().Retrieve(KeyResource,"api"); credential.RetrievePassword(); return credential.Password; }
        catch(System.Exception e) when(e.HResult==unchecked((int)0x80070490)) { return Environment.GetEnvironmentVariable("OPENAI_API_KEY"); }
    }
    private ModelList? coordinatorCatalog, workerCatalog;

    private async void ChooseModels(object sender,RoutedEventArgs e)
    {
        var chat=current;
        if(chat==null || runs.ContainsKey(chat))return;
        var dialog=new ModelPickerDialog(Surface.XamlRoot,chat,store.DirectoryPath,coordinatorCatalog,workerCatalog);
        try
        {
            var result=await dialog.ShowAsync();
            coordinatorCatalog=dialog.CoordinatorCatalog??coordinatorCatalog;
            workerCatalog=dialog.WorkerCatalog??workerCatalog;
            if(result==ContentDialogResult.Primary && !closing && current==chat && !runs.ContainsKey(chat) &&
                dialog.SelectedCoordinator is ModelChoice c && dialog.SelectedWorker is ModelChoice w)
            {
                if(chat.Coordinator.Effort!=null && c.Effort==null)chat.RestoreCoordinatorDefault=true;
                if(dialog.NewApiKey is string key)
                    new Windows.Security.Credentials.PasswordVault().Add(new Windows.Security.Credentials.PasswordCredential(KeyResource,"api",key));
                chat.Coordinator=c;chat.Worker=w;chat.UseProviderWorkerDefault=dialog.UseProviderWorkerDefault;
                store.Save(chat);DrawCurrent();
            }
        }
        catch(Exception ex){if(!closing)Notify(ex.Message);}
    }
}
