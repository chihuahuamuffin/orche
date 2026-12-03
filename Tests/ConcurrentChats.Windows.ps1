# Run with PowerShell on Windows, a published Orche.exe, and the built Workbench.Tests.exe.
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $FixturePath
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root=[IO.Directory]::CreateTempSubdirectory('orche-concurrent-chats-').FullName
$project=[IO.Directory]::CreateDirectory((Join-Path $root 'project')).FullName
$fixture=(Resolve-Path -LiteralPath $FixturePath).Path
$start=[Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $AppPath).Path)
$start.UseShellExecute=$false
$start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
$start.ArgumentList.Add('--project');$start.ArgumentList.Add($project)
$start.Environment['NEON_WORKBENCH_STATE']=Join-Path $root 'state'
$start.Environment['NEON_WORKBENCH_AGY']=$start.Environment['NEON_WORKBENCH_CODEX']=$fixture
$start.Environment['ORCHE_QUOTA_FIXTURE']=$start.Environment['ORCHE_TEST_STATE']=$root
$start.Environment['ORCHE_TEST_SCENARIO']='success'
$start.Environment['ORCHE_TEST_GATE']='1'
$scope=[Windows.Automation.TreeScope]::Descendants
$type=[Windows.Automation.AutomationElement]
function ById($id){$window.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($type::AutomationIdProperty,$id))}
function ByName($name){$window.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($type::NameProperty,$name))}
function Click($button){$button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()}
function SetDraft($value){(ById 'Composer').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value)}
function WaitFor($label,[scriptblock]$condition){
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do{
        if(&$condition){return}
        if($instance.HasExited){break}
        Start-Sleep -Milliseconds 100
    }while($clock.Elapsed.TotalSeconds -lt 15)
    throw "Failed: $label ($root)"
}
function RingCount{
    (ById 'ThreadList').FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::AutomationIdProperty,'SessionActivityRing')).Count
}
$instance=[Diagnostics.Process]::Start($start)
try{
    WaitFor 'window' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
    $window=$type::FromHandle($instance.MainWindowHandle)
    WaitFor 'composer' {ById 'Composer'}
    SetDraft 'first chat';Click (ById 'SendButton')
    WaitFor 'first worker assignment' {ByName '분담 계획'}
    Click (ByName 'project 새 대화')
    WaitFor 'new conversation' {ByName '어떤 작업을 맡길까요?'}
    SetDraft 'second chat'
    WaitFor 'second conversation can send' {(ById 'SendButton').Current.IsEnabled}
    Click (ById 'SendButton')
    WaitFor 'both conversations running' {(RingCount) -eq 2 -and (ByName '분담 계획')}
    Click (ById 'StopButton')
    WaitFor 'only the selected conversation stopped' {(RingCount) -eq 1 -and (ById 'ChatStatus').Current.Name -eq '중지됨'}
    [IO.File]::WriteAllText((Join-Path $root 'release'),'go')
    WaitFor 'first conversation finished in the background' {(RingCount) -eq 0 -and (ById 'UnreadResult')}
    Write-Output 'PASS sending and stopping another conversation while the first is running'
}finally{
    [IO.File]::WriteAllText((Join-Path $root 'release'),'go')
    if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}
    $instance.Dispose()
}
