using LocalWorkbench.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LocalWorkbench;

public sealed record QuotaRow(string Initial,string Label,double Value,string Detail,Visibility LabelVisibility,string Marker)
{
    public Visibility MarkerVisibility=>Marker.Length==0?Visibility.Collapsed:Visibility.Visible;
}

public sealed partial class MainWindow
{
    private readonly Dictionary<QuotaProvider,QuotaSnapshot> quotaSnapshots=new();
    private readonly Dictionary<QuotaProvider,string> quotaErrors=new();
    private CancellationTokenSource? quotaRequest;

    private async void RefreshQuotaClicked(object sender,RoutedEventArgs e)
    {
        if(closing || quotaRequest!=null)return;
        using var request=new CancellationTokenSource();
        quotaRequest=request;
        QuotaRefresh.IsEnabled=false;
        QuotaRefreshIcon.Visibility=Visibility.Collapsed;
        QuotaLoading.Visibility=Visibility.Visible;
        QuotaLoading.IsActive=true;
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
    private static string Percent(double value)=>value switch
    {
        >0 and <1=>"<1%", >99 and <100=>">99%", _=>$"{value:0}%"
    };
    private static string Period(string period)=>period switch
    {
        "5h"=>"5시간","weekly"=>"주간","daily"=>"일간","primary"=>"기본","secondary"=>"추가","individual"=>"개인 지출 한도",_=>period
    };
    private (QuotaRow Row,string Inline) QuotaDisplay(QuotaProvider provider,string model,string label,string initial)
    {
        var snapshot=quotaSnapshots.GetValueOrDefault(provider);
        var group=snapshot?.ForModel(provider,model);
        string? error=quotaErrors.GetValueOrDefault(provider);
        var windows=group?.Windows.OrderBy(w=>w.Period=="weekly"?1:0).ToArray()??[];
        double? remaining=windows.Length==0?null:windows.Min(w=>w.RemainingPercent);
        string summary=remaining.HasValue?Percent(remaining.Value):"—";
        var detail=new List<string>{label+" 잔여량"};
        if(error!=null)detail.Add(error);
        if(windows.Length==0)detail.Add(snapshot==null?"새로고침을 눌러 확인하세요.":"이 모델 그룹의 한도가 제공되지 않았습니다.");
        foreach(var window in windows)
        {
            string reset=window.ResetsAt is {} t?$"{t.ToLocalTime():MM.dd HH:mm} 초기화":"초기화 시각 미제공";
            detail.Add($"{Period(window.Period)} {Percent(window.RemainingPercent)} · {reset}");
        }
        if(snapshot!=null)detail.Add($"마지막 조회 {snapshot.CheckedAt.ToLocalTime():MM.dd HH:mm}");
        var row=new QuotaRow(initial,label+"  "+summary+(error==null?"":" !"),remaining??0,
            string.Join("\n",detail),Sidebar.Visibility,error!=null?"!":remaining.HasValue?"":"?");
        string inline=windows.Length==0?"—":string.Join(" · ",windows.Select(w=>Period(w.Period)+" "+Percent(w.RemainingPercent)));
        return (row,inline+(error==null?"":" !"));
    }
    private void DrawQuota()
    {
        var leader=current?.Coordinator;
        var gemini=QuotaDisplay(QuotaProvider.Antigravity,"gemini","Gemini","G");
        var codex=QuotaDisplay(QuotaProvider.Codex,"codex","Codex","C");
        QuotaRow[] rows=[gemini.Row,codex.Row];
        if(QuotaRows.ItemsSource is not QuotaRow[] previous || !previous.SequenceEqual(rows))QuotaRows.ItemsSource=rows;

        var selected=leader==null || leader.Id.StartsWith("gemini",StringComparison.OrdinalIgnoreCase)
            ?gemini:QuotaDisplay(QuotaProvider.Antigravity,leader.Id,leader.Name,"A");
        var worker=current?.Worker;
        var selectedWorker=worker==null?codex:QuotaDisplay(QuotaProvider.Codex,worker.Id,"Codex","C");
        LeaderName.Text=leader?.Label??"모델";
        LeaderQuota.Text=current==null?"":"  "+selected.Inline;
        RouteArrow.Text=current==null?"":"   →   ";
        WorkerName.Text=worker?.Label??"";
        WorkerQuota.Text=current==null?"":"  "+selectedWorker.Inline;
        string detail=current==null?"지휘 및 작업 모델 선택":$"{leader!.Label}\n{selected.Row.Detail}\n\n{worker!.Label}\n{selectedWorker.Row.Detail}";
        if(AutomationProperties.GetHelpText(ModelButton)!=detail)
        {
            ToolTipService.SetToolTip(ModelQuotaHint,detail+"\n모델 선택 · Ctrl+Shift+M");
            AutomationProperties.SetHelpText(ModelButton,detail);
        }
    }
}
