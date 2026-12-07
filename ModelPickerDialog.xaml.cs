using LocalWorkbench.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LocalWorkbench;

public sealed partial class ModelPickerDialog : ContentDialog
{
    private sealed class RolePicker
    {
        private static readonly EffortChoice providerDefault=new("","기본값");
        private static readonly EffortChoice automatic=new("orche:auto","자동");
        private readonly ComboBox model,effort;
        private readonly Action changed;
        private readonly bool isWorker;
        private ModelChoice draftModel;
        private readonly Dictionary<string,EffortChoice?> draftLevels=new(StringComparer.Ordinal);
        private bool filling;
        public ModelList? Catalog { get; private set; }
        public ModelChoice? Selection => model.SelectedItem is ModelChoice m && effort.SelectedItem is EffortChoice e
            ? m with { Effort=e==automatic || e==providerDefault?null:e } : null;
        public bool UsesProviderDefault => Equals(effort.SelectedItem,providerDefault);

        public RolePicker(ComboBox model,ComboBox effort,ModelChoice original,Action changed,bool isWorker=false,bool useProviderDefault=false)
        {
            this.model=model;this.effort=effort;this.changed=changed;this.isWorker=isWorker;
            draftModel=original;draftLevels[original.Id]=original.Effort ?? (useProviderDefault?providerDefault:null);
            model.SelectionChanged+=(_,_)=>{
                if(filling || model.SelectedItem is not ModelChoice next)return;
                draftModel=next;
                filling=true;
                try{FillLevels();}finally{filling=false;}
                changed();
            };
            effort.SelectionChanged+=(_,_)=>{
                if(!filling && effort.SelectedItem is EffortChoice e)draftLevels[draftModel.Id]=e;
                changed();
            };
        }
        public void Fill(ModelList catalog)
        {
            Catalog=catalog;
            filling=true;
            try
            {
                var choices=catalog.Choices.Count>0?catalog.Choices:[draftModel];
                if(isWorker && catalog.AutoWorker is {} autoModel)choices=[autoModel,..choices];
                model.PlaceholderText=$"이전 선택 {draftModel.Name} · 새 모델 선택";
                model.ItemsSource=choices;
                model.SelectedItem=choices.FirstOrDefault(item=>item.Id==draftModel.Id);
                FillLevels();
            }
            finally{filling=false;}
        }
        private void FillLevels()
        {
            var previous=draftLevels.GetValueOrDefault(draftModel.Id);
            var selected=model.SelectedItem as ModelChoice;
            EffortChoice[]? levels=null;
            if(selected!=null)levels=Catalog?.EffortsFor(selected.Id);
            var choices=new List<EffortChoice>{providerDefault};
            if(isWorker)choices.Insert(0,automatic);
            if(levels!=null)choices.AddRange(levels);
            else if(previous is {Id.Length:>0} && previous!=automatic)choices.Add(previous);
            var match=previous==null?choices[0]:choices.FirstOrDefault(item=>item.Id==previous.Id);
            effort.PlaceholderText="다시 선택";
            effort.ItemsSource=choices;
            effort.SelectedItem=match;
            effort.IsEnabled=selected!=null && (choices.Count>1 || match==null);
        }
    }

    private readonly RolePicker coordinator,worker;
    private readonly string directory;
    private readonly ModelChoice originalLeader;
    private readonly CancellationTokenSource lifetime=new();
    private bool loading;
    public ModelList? CoordinatorCatalog { get; private set; }
    public ModelList? WorkerCatalog=>worker.Catalog;
    public ModelChoice? SelectedCoordinator=>coordinator.Selection;
    public ModelChoice? SelectedWorker=>worker.Selection;
    public bool UseProviderWorkerDefault=>worker.UsesProviderDefault;

    public ModelPickerDialog(XamlRoot root,Conversation chat,string directory,ModelList? previousCoordinator,ModelList? previousWorker)
    {
        InitializeComponent();
        XamlRoot=root;this.directory=directory;originalLeader=chat.Coordinator;
        Panel.Width=Math.Clamp(root.Size.Width-88,225,364);
        coordinator=new(CoordinatorPicker,CoordinatorEffort,chat.Coordinator,UpdateApply);
        worker=new(WorkerPicker,WorkerEffort,chat.Worker,UpdateApply,isWorker:true,useProviderDefault:chat.UseProviderWorkerDefault);
        Opened+=async (_,_)=>await Load(previousCoordinator,previousWorker);
        Closing+=(_,_)=>lifetime.Cancel();
        Closed+=(_,_)=>lifetime.Dispose();
    }
    private void UpdateApply()
    {
        bool api=coordinator?.Selection?.Provider=="OpenAI API";
        ApiKey.Visibility=api?Visibility.Visible:Visibility.Collapsed;
        IsPrimaryButtonEnabled=!loading && coordinator?.Selection!=null && worker?.Selection!=null;
    }
    internal string? NewApiKey=>SelectedCoordinator?.Provider=="OpenAI API" && !string.IsNullOrWhiteSpace(ApiKey.Password)?ApiKey.Password.Trim():null;
    private async void RefreshClicked(object sender,RoutedEventArgs e)=>await Load(null,null);
    private async Task Load(ModelList? cachedCoordinator,ModelList? cachedWorker)
    {
        if(loading)return;
        var token=lifetime.Token;
        loading=true;UpdateApply();
        RefreshModels.IsEnabled=false;
        CoordinatorPicker.IsEnabled=WorkerPicker.IsEnabled=CoordinatorEffort.IsEnabled=WorkerEffort.IsEnabled=false;
        if(new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)RefreshAnimation.Begin();
        CatalogStatus.Text="모델 목록을 불러오는 중…";CatalogStatus.Visibility=Visibility.Visible;
        try
        {
            Task<ModelList> Get(bool leader,ModelList? cached)=>cached is {Note:null}
                ?Task.FromResult(cached):ModelCatalog.Load(leader,directory,token);
            var a=Get(true,cachedCoordinator);var b=Get(false,cachedWorker);
            await Task.WhenAll(a,b);
            if(token.IsCancellationRequested)return;
            CoordinatorCatalog=await a;
            var antigravity=CoordinatorCatalog;
            if(antigravity.Choices.Count==0 && originalLeader.Provider=="Antigravity")
                antigravity=antigravity with { Choices=[originalLeader] };
            coordinator.Fill(ModelCatalog.Leaders(antigravity,await b));worker.Fill(await b);
            CatalogStatus.Text=string.Join("\n",new[]{coordinator.Catalog?.Note is string c?"Antigravity · "+c:null,
                worker.Catalog?.Note is string w?"Codex · "+w:null}.OfType<string>());
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(Exception ex){if(!token.IsCancellationRequested)CatalogStatus.Text=ex.Message;}
        finally
        {
            RefreshAnimation.Stop();
            if(!token.IsCancellationRequested)
            {
                CatalogStatus.Visibility=CatalogStatus.Text.Length>0?Visibility.Visible:Visibility.Collapsed;
                CoordinatorPicker.IsEnabled=WorkerPicker.IsEnabled=RefreshModels.IsEnabled=true;
                loading=false;UpdateApply();
            }
        }
    }
}
