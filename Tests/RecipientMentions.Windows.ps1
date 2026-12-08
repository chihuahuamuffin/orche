# Run with PowerShell on Windows, a published Orche.exe, and the built Workbench.Tests.exe.
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $FixturePath
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root=[IO.Directory]::CreateTempSubdirectory('orche-mentions-').FullName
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
        if(&$condition){Write-Output "PASS $label";return}
        if($instance.HasExited){break}
        Start-Sleep -Milliseconds 100
    }while($clock.Elapsed.TotalSeconds -lt 15)
    if($window){$window.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object {"$($_.Current.AutomationId) $($_.Current.Name)"} | Select-Object -Last 90 | Out-Host}
    throw "Failed: $label ($root)"
}
function DraftAtEnd($value){
    SetDraft $value
    $range=(ById 'Composer').GetCurrentPattern([Windows.Automation.TextPattern]::Pattern).DocumentRange
    $range.MoveEndpointByRange([Windows.Automation.Text.TextPatternRangeEndpoint]::Start,$range,[Windows.Automation.Text.TextPatternRangeEndpoint]::End)
    $range.Select()
}
[IO.File]::WriteAllText((Join-Path $project 'example.txt'),'example')
$instance=[Diagnostics.Process]::Start($start)
try{
    WaitFor 'window' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
    $window=$type::FromHandle($instance.MainWindowHandle)
    WaitFor 'composer' {ById 'Composer'}
    DraftAtEnd 'read @example'
    WaitFor 'mid-sentence file' {ByName 'example.txt'}
    if(ByName '프로젝트 PM · 프로젝트 전체'){throw 'Unexpected mid-sentence target'}
    DraftAtEnd '@'
    WaitFor 'targets and files' {(ByName '프로젝트 PM · 프로젝트 전체') -and (ByName '파일 · example.txt')}
    Click (ByName '프로젝트 PM · 프로젝트 전체')
    WaitFor 'selected PM' {(ById 'Composer').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -eq '@프로젝트 PM '}
    SetDraft '@프로젝트 PM 상태 점검'
    Click (ById 'SendButton')
    WaitFor 'sent message links to PM' {ByName '@프로젝트 PM'}
    Click (ByName '@프로젝트 PM')
    WaitFor 'target PM received instruction' {(ByName '상태 점검') -and (ByName '작업 보드')}
    function OptionStarting($prefix){
        $list=ById 'FileMentions'
        if($list){$chatTitle=(ById 'ChatTitle').Current.Name;return $list.FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)) | Where-Object {$_.Current.Name.StartsWith($prefix) -and ($prefix -ne '워커 ·' -or $_.Current.Name.EndsWith(" · $chatTitle"))} | Select-Object -First 1}
    }
    function SendTo($kind,$instruction){
        DraftAtEnd "@$kind"
        WaitFor "$kind available" {OptionStarting "$kind ·"}
        Click (OptionStarting "$kind ·")
        $value=(ById 'Composer').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
        if(!$value.StartsWith("@$kind(")){throw "Recipient not selected: $value"}
        SetDraft ($value+$instruction)
        Click (ById 'SendButton')
        return $value.TrimEnd()
    }
    $sent=@(SendTo '세션 리더' '두 가지 관점에서 조사해줘')
    $leader=$sent[-1]
    WaitFor 'sent message links to leader' {ByName $leader}
    Click (ByName $leader)
    WaitFor 'target session started assigned workers' {ByName '분담 계획'}
    $sent=@(SendTo '워커' '해당 워커에서만 추가로 확인')
    $worker=$sent[-1]
    WaitFor 'worker accepted directed instruction' {ByName '해당 워커에서만 추가로 확인'}
    Click (ByName $worker)
    WaitFor 'worker detail opened' {ById 'TurnPicker'}
    Write-Output 'PASS project PM, session leader, live worker delivery and navigation'
}catch{Write-Output $_.ScriptStackTrace;throw}finally{
    [IO.File]::WriteAllText((Join-Path $root 'release'),'go')
    if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}
    $instance.Dispose()
}
