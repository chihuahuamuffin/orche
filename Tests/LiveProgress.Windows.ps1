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

foreach($marker in 'hold-answer','hold-translation'){[IO.File]::WriteAllText((Join-Path $root $marker),'')}
$start.Environment['ORCHE_STEER_TEST']='progress-history'
$instance=[Diagnostics.Process]::Start($start)
try{
    WaitFor 'window' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
    $window=$type::FromHandle($instance.MainWindowHandle)
    WaitFor 'composer' {ById 'Composer'}
    SetDraft '대기열을 확인해줘'
    Click (ById 'SendButton')
    WaitFor 'first readable explanation' {(ById 'LiveDetail').Current.Name -eq '대기열을 살펴보고 있습니다.'}
    [IO.File]::WriteAllText((Join-Path $root 'next-note'),'')
    WaitFor 'translation request' {Test-Path (Join-Path $root 'translations.log')}
    if((ById 'LiveDetail').Current.Name -ne '대기열을 살펴보고 있습니다.'){throw 'existing explanation replaced during translation'}
    [IO.File]::WriteAllText((Join-Path $root 'release-translation'),'')
    WaitFor 'translated summary' {(ById 'LiveDetail').Current.Name -eq '세션이 대기열을 소유하는지 확인하고 있습니다.'}
    Click (ById 'ProgressDetailsButton')
    WaitFor 'history and activity visible' {(ByName '진행 설명') -and (ByName '최근 활동')}
    Write-Output 'PASS unified progress, retained Korean summary while translating, updated translation and expanded history'
}finally{
    foreach($marker in 'next-note','release-translation','release-answer'){[IO.File]::WriteAllText((Join-Path $root $marker),'')}
    if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}
    $instance.Dispose()
}
