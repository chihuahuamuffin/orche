using LocalWorkbench.Core;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LocalWorkbench;

public sealed record QuotaRow(DataTemplate Logo,string Label,string Periods,double Value,QuotaDetail Source,Visibility LabelVisibility,string Marker)
    : QuotaRowDetail(Source, DateTimeOffset.Now)
{
    public Visibility MarkerVisibility=>Marker.Length==0?Visibility.Collapsed:Visibility.Visible;
}

public sealed partial class MainWindow
{
    private readonly Dictionary<QuotaProvider,QuotaSnapshot> quotaSnapshots=new();
    private readonly Dictionary<QuotaProvider,string> quotaErrors=new();
    private CancellationTokenSource? quotaRequest;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer quotaTimer;
    private readonly TimeSpan quotaInterval=TimeSpan.FromMinutes(5);
    private long? lastQuotaAttempt;
    private bool quotaHovered;

    private void QuotaPointerEntered(object sender,Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        quotaHovered=true;
        UpdateQuotaRefreshVisibility();
    }
    private void QuotaPointerExited(object sender,Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        quotaHovered=false;
        UpdateQuotaRefreshVisibility();
    }
    private void QuotaRefreshFocusChanged(object sender,RoutedEventArgs e)=>UpdateQuotaRefreshVisibility();
    private void UpdateQuotaRefreshVisibility() =>
        QuotaRefresh.Opacity=quotaHovered || QuotaRefresh.FocusState is FocusState.Keyboard or FocusState.Programmatic ? 1 : 0;

    private void ScheduleQuota()
    {
        quotaTimer.Stop();
        if(closing || !Surface.IsLoaded || !AppWindow.IsVisible || quotaRequest!=null)return;
        var delay=lastQuotaAttempt is long start ? quotaInterval-Stopwatch.GetElapsedTime(start) : TimeSpan.Zero;
        if(delay<=TimeSpan.Zero){_=RefreshQuotas();return;}
        quotaTimer.Interval=delay;
        quotaTimer.Start();
    }
    private async void RefreshQuotaClicked(object sender,RoutedEventArgs e)=>await RefreshQuotas();
    private async Task RefreshQuotas()
    {
        if(closing || quotaRequest!=null)return;
        using var request=new CancellationTokenSource();
        quotaRequest=request;
        lastQuotaAttempt=Stopwatch.GetTimestamp();
        quotaTimer.Stop();
        QuotaRefresh.IsEnabled=false;
        QuotaRefreshIcon.Visibility=Visibility.Collapsed;
        QuotaLoading.Visibility=Visibility.Visible;
        QuotaLoading.IsActive=true;
        DrawQuota();
        try
        {
            await Task.WhenAll(RefreshQuota(QuotaProvider.Antigravity,request.Token),RefreshQuota(QuotaProvider.Codex,request.Token));
        }
        finally
        {
            quotaRequest=null;
            if(!closing)
            {
                QuotaRefresh.IsEnabled=true;
                QuotaRefreshIcon.Visibility=Visibility.Visible;
                QuotaLoading.IsActive=false;
                QuotaLoading.Visibility=Visibility.Collapsed;
                DrawQuota();
                ScheduleQuota();
            }
        }
    }
    private async Task RefreshQuota(QuotaProvider provider,CancellationToken ct)
    {
        try
        {
            var value=await AccountQuota.Read(provider,store.DirectoryPath,ct);
            if(ct.IsCancellationRequested)return;
            quotaSnapshots[provider]=value;
            quotaErrors.Remove(provider);
            try { store.SaveQuota(provider,value); }
            catch(Microsoft.Data.Sqlite.SqliteException){quotaErrors[provider]="새 잔여량을 이 기기에 저장하지 못했습니다.";}
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){return;}
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested)return;
            quotaErrors[provider]=ex switch
            {
                FileNotFoundException=>"CLI를 찾을 수 없습니다.",
                OperationCanceledException=>"조회 시간이 초과됐습니다.",
                InvalidDataException=>"잔여 한도 정보가 없습니다.",
                _=>"잔여량을 조회하지 못했습니다. CLI 로그인과 연결을 확인하세요."
            };
        }
        DrawQuota();
    }
    private QuotaRow QuotaDisplay(QuotaProvider provider,string model,string label)
    {
        var snapshot=quotaSnapshots.GetValueOrDefault(provider);
        var group=snapshot?.ForModel(provider,model);
        string? error=quotaErrors.GetValueOrDefault(provider);
        double? remaining=QuotaFormatting.MinRemainingPercent(group);
        string periods=string.Join("\n",QuotaFormatting.DisplayLines(group));
        var source=new QuotaDetail(label,group,snapshot?.CheckedAt,error,quotaRequest!=null);
        var logo=(DataTemplate)Application.Current.Resources[provider==QuotaProvider.Codex?"OpenAILogo":"GeminiLogo"];
        return new QuotaRow(logo,label,periods,remaining??0,source,
            Sidebar.Visibility,error!=null?"!":remaining.HasValue?"":"?");
    }
    private void QuotaToolTipOpened(object sender,RoutedEventArgs e)
    {
        if(sender is ToolTip { Tag: QuotaRow row })row.RefreshDetail(DateTimeOffset.Now);
    }
    private void DrawQuota()
    {
        var leader=current?.Coordinator;
        var warning="";
        if(leader!=null && leader.Provider!="OpenAI API")
        {
            var provider=leader.Provider=="Codex"?QuotaProvider.Codex:QuotaProvider.Antigravity;
            var snapshot=quotaSnapshots.GetValueOrDefault(provider);
            string id=provider==QuotaProvider.Codex?leader.Id["codex:".Length..]:leader.Id;
            if(snapshot?.ForModel(provider,id) is {} group)
            {
                var now=DateTimeOffset.Now;
                var empty=QuotaFormatting.OrderedWindows(group)
                    .Where(w=>w.RemainingPercent==0 && (w.ResetsAt==null || w.ResetsAt>now))
                    .Select(w=>QuotaFormatting.WindowLabel(w.Period)+" 잔여 0%"+
                        (w.ResetsAt is {} reset?$" ({reset.ToLocalTime():MM.dd HH:mm} 초기화 예정)":"")).ToArray();
                if(empty.Length>0)
                    warning=$"지휘 모델 {leader.Name} · {string.Join(" · ",empty)} · {snapshot.CheckedAt.ToLocalTime():MM.dd HH:mm} 조회";
            }
        }
        LeaderQuotaWarning.Text=warning;
        LeaderQuotaWarning.Visibility=ToVisibility(warning.Length>0);
        var gemini=QuotaDisplay(QuotaProvider.Antigravity,"gemini","Gemini");
        var codex=QuotaDisplay(QuotaProvider.Codex,"codex","Codex");
        if(!gemini.Equals(GeminiQuotaRow.Content))GeminiQuotaRow.Content=gemini;
        if(!codex.Equals(CodexQuotaRow.Content))CodexQuotaRow.Content=codex;

        var selected=leader==null || leader.Id.StartsWith("gemini",StringComparison.OrdinalIgnoreCase)
            ?gemini:QuotaDisplay(QuotaProvider.Antigravity,leader.Id,leader.Name);
        var worker=current?.Worker;
        var selectedWorker=worker==null?codex:QuotaDisplay(QuotaProvider.Codex,worker.Id,"Codex");
        LeaderName.Text=leader?.Name??"모델";
        LeaderEffort.Text=leader==null?"":" · "+(leader.Effort?.Name??"기본값");
        RouteArrow.Text=current==null?"":"   →   ";
        WorkerName.Text=worker?.Name??"";
        WorkerEffort.Text=worker==null?"":" · "+(worker.Effort?.Name??(current!.UseProviderWorkerDefault?"기본값":"자동"));
        string detail=current==null?"지휘 및 작업 모델 선택":$"{leader!.Label}\n{(leader.Provider=="OpenAI API"?"OpenAI API 크레딧 사용":leader.Provider=="Codex"?codex.Detail:selected.Detail)}\n\n{worker!.Label}\n{selectedWorker.Detail}";
        if(AutomationProperties.GetHelpText(ModelButton)!=detail)
        {
            ToolTipService.SetToolTip(ModelQuotaHint,detail+"\n모델 선택 · Ctrl+Shift+M");
            AutomationProperties.SetHelpText(ModelButton,detail);
        }
    }
}
