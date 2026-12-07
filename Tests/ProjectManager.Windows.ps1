# Run with PowerShell on Windows, a published Orche.exe, and the built Workbench.Tests.exe.
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $FixturePath
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root=[IO.Directory]::CreateTempSubdirectory('orche-pm-').FullName
$project=[IO.Directory]::CreateDirectory((Join-Path $root 'project')).FullName
$fixture=(Resolve-Path -LiteralPath $FixturePath).Path
$start=[Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $AppPath).Path)
$start.UseShellExecute=$false
$start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
$start.ArgumentList.Add('--project');$start.ArgumentList.Add($project)
$start.Environment['NEON_WORKBENCH_STATE']=Join-Path $root 'state'
$start.Environment['NEON_WORKBENCH_AGY']=$start.Environment['NEON_WORKBENCH_CODEX']=$fixture
$start.Environment['ORCHE_QUOTA_FIXTURE']=$start.Environment['ORCHE_TEST_STATE']=$root
$start.Environment['ORCHE_TEST_SCENARIO']='pm-board'
$start.Environment['ORCHE_TEST_GATE']='1'
$scope=[Windows.Automation.TreeScope]::Descendants
$type=[Windows.Automation.AutomationElement]
function ById($id){$window.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($type::AutomationIdProperty,$id))}
function ByName($name){$window.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($type::NameProperty,$name))}
function Click($button){
    $pattern=$null
    if($button.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)){$pattern.Invoke()}
    else{$button.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()}
}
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

    Click (ByName '프로젝트 PM 열기')
    WaitFor 'PM chat is default' {(ById 'PmBoardTab') -and (ById 'Composer') -and !(ByName '대기열에 작업 추가')}
    SetDraft '네 작업을 배정해줘'
    Click (ById 'SendButton')
    Click (ById 'PmBoardTab')
    WaitFor 'two running and two queued' {(ByName '진행 중  2') -and (ByName '1. third') -and (ByName '2. fourth')}
    Click (ById 'PmChatTab')
    WaitFor 'informational delegation report' {ByName '네 작업을 배정했습니다.'}
    if((ByName 'first · 세션 보기') -or (ByName 'first 세션 열기')){throw 'informational report added a separate shortcut'}
    Click (ById 'PmBoardTab')
    Click (ByName 'first 세션 보기')
    WaitFor 'board title opens conversation' {(ById 'Composer') -and !(ByName '전체 세션 열기') -and !(ByName '대기열에 작업 추가')}
    Click (ByName '프로젝트 PM 열기')
    Click (ById 'PmBoardTab')
    Click (ByName 'fourth ↑')
    WaitFor 'queue reordered' {ByName '1. fourth'}
    Click (ByName 'first 일시중단')
    WaitFor 'fourth dispatched and first paused' {(ByName 'first 재개') -and (ByName 'fourth 세션 보기') -and (ByName '1. third')}
    Click (ById 'PmChatTab')
    SetDraft '없는 제목 세션 재개해줘'
    Click (ById 'SendButton')
    Click (ById 'PmBoardTab')
    WaitFor 'missing name creates no work' {(ByName '대기열  1') -and (ByName 'first 재개')}
    Click (ById 'PmChatTab')
    SetDraft 'ir 세션 재개해줘'
    Click (ById 'SendButton')
    Click (ById 'PmBoardTab')
    WaitFor 'ambiguous title does not dispatch' {(ByName '대기열  1') -and (ByName 'first 재개')}
    Click (ByName 'project 새 대화')
    WaitFor 'regular session ready' {ByName '어떤 작업을 맡길까요?'}
    SetDraft 'first 세션 재개해줘'
    Click (ById 'SendButton')
    WaitFor 'regular session consumed command' {(ById 'Composer').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -eq ''}
    Click (ByName '프로젝트 PM 열기')
    Click (ById 'PmBoardTab')
    WaitFor 'resume respects queue' {ByName '2. first'}
    Click (ByName 'third 일시중단')
    WaitFor 'queued work paused' {(ByName 'third 재개') -and (ByName '1. first')}
    Click (ByName 'second 일시중단')
    WaitFor 'first resumed' {(ByName 'second 재개') -and (ByName 'first 일시중단') -and (ByName '대기열  0')}
    Click (ByName '프로젝트 PM 열기')
    WaitFor 'same PM reopened' {(ByName 'third 재개') -and (ByName '진행 중  2')}
    Click (ById 'PmChatTab')
    SetDraft '세 번째 배정에 새 지침을 전달해'
    Click (ById 'SendButton')
    Click (ById 'PmBoardTab')
    WaitFor 'unstarted work requeued with PM instructions' {ByName '1. third'}
    Click (ByName 'third 일시중단')
    WaitFor 'unstarted work paused again' {ByName 'third 재개'}
    $instance.Kill($true);$instance.WaitForExit();$instance.Dispose()
    $instance=[Diagnostics.Process]::Start($start)
    WaitFor 'reopened window' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
    $window=$type::FromHandle($instance.MainWindowHandle)
    WaitFor 'project available' {ByName '프로젝트 PM 열기'}
    Click (ByName '프로젝트 PM 열기')
    Click (ById 'PmBoardTab')
    WaitFor 'interrupted tasks recover as paused' {(ByName '진행 중  0') -and (ByName 'first 재개') -and (ByName 'third 재개') -and (ByName 'fourth 재개')}
    Click (ById 'PmChatTab')
    SetDraft '첫 번째 세션의 남은 일을 계속 맡겨'
    Click (ById 'SendButton')
    Click (ById 'PmBoardTab')
    WaitFor 'resume after restart' {(ByName '진행 중  1') -and (ByName 'first 일시중단')}
    [IO.File]::WriteAllText((Join-Path $root 'release'),'go')
    WaitFor 'queue drained' {ByName '진행 중  0'}
    Click (ByName 'third 재개')
    WaitFor 'first dispatch delivers original assignment and saved resumption instructions' {Test-Path (Join-Path $root 'third-resume-received')}
    Write-Output 'PASS WinUI PM delegation, two running slots, reorder, pause, resume and singleton navigation'
}finally{
    [IO.File]::WriteAllText((Join-Path $root 'release'),'go')
    if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}
    $instance.Dispose()
}
