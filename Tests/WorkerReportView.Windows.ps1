# Exercise the published WinUI app with isolated provider fixtures and saved chat state.
param([Parameter(Mandatory)][string]$AppPath, [Parameter(Mandatory)][string]$FixturePath)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root=[IO.Directory]::CreateTempSubdirectory('orche-worker-reports-').FullName
$project=[IO.Directory]::CreateDirectory((Join-Path $root 'project')).FullName
$start=[Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $AppPath).Path)
$start.UseShellExecute=$false
$start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
$start.ArgumentList.Add('--project');$start.ArgumentList.Add($project)
$start.Environment['NEON_WORKBENCH_STATE']=Join-Path $root 'state'
$start.Environment['NEON_WORKBENCH_AGY']=$start.Environment['NEON_WORKBENCH_CODEX']=(Resolve-Path -LiteralPath $FixturePath).Path
$start.Environment['ORCHE_QUOTA_FIXTURE']=$start.Environment['ORCHE_TEST_STATE']=$root
$start.Environment['ORCHE_TEST_GATE']='1'
$start.Environment['ORCHE_TEST_SCENARIO']='worker-judgment'
$type=[Windows.Automation.AutomationElement]
$scope=[Windows.Automation.TreeScope]::Descendants
function Id($key){$window.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($type::AutomationIdProperty,$key))}
function Names($area){
    $region=Id $area
    if($region){$region.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object {$_.Current.Name}}
}
function Button($area,$pattern){
    $region=Id $area
    if($region){$region.FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::ControlTypeProperty,[Windows.Automation.ControlType]::Button)) |
        Where-Object {$_.Current.Name -like $pattern} | Select-Object -First 1}
}
function Click($button){$button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()}
function WaitFor($label,[scriptblock]$condition){
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do{
        if(&$condition){return}
        if($instance.HasExited){break}
        Start-Sleep -Milliseconds 80
    }while($clock.Elapsed.TotalSeconds -lt 14)
    throw "Failed: $label ($root); transcript: $(Names Transcript); details: $(Names DetailScroll)"
}
function Boot{
    $script:instance=[Diagnostics.Process]::Start($start)
    WaitFor 'window' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
    $script:window=$type::FromHandle($instance.MainWindowHandle)
    WaitFor 'composer' {Id Composer}
}
function StopFixture{if($instance -and !$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}}
function Release($name){[IO.File]::WriteAllText((Join-Path $root $name),'go')}
function CheckFinal{
    WaitFor 'coordinator judgment visible' {(Names Transcript) -contains '미해결 근거가 남았습니다.'}
    if((Names Transcript) -notcontains '두 보고는 일치하지만 실패한 가설의 근거가 부족해 한 번 더 확인하겠습니다.'){throw 'missing coordinator decision after worker reports'}
    if((Names Transcript) -match 'evidence-alpha|evidence-gamma|beta failure|evidence-recheck'){throw 'worker text in the central conversation'}
    $card=Id WorkerSummary
    $pattern=$card.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    if($pattern.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Collapsed){throw 'Final worker record should start collapsed'}
    if(!(Names 'WorkerSummary' | Where-Object {$_ -match 'Astra|Sol'})){throw 'collapsed worker model missing'}
    WaitFor 'worker card expanded' {
        try {
            $fold=(Id WorkerSummary).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
            if($fold.Current.ExpandCollapseState -eq [Windows.Automation.ExpandCollapseState]::Collapsed){$fold.Expand()}
            $true
        }catch{$false}
    }
    foreach($name in 'alpha','gamma','beta'){
        $pattern=if($name -eq 'beta'){'beta*실패 보고 보기'}else{$name+'*보고 보기'}
        $body=if($name -eq 'beta'){'beta failure'}else{'evidence-'+$name}
        WaitFor "expanded report link $name" {Button Transcript $pattern}
        WaitFor "open report $name" {try {Click (Button Transcript $pattern);$true}catch{$false}}
        WaitFor "selected report $name opened" {(Names DetailScroll) -match ([regex]::Escape($body))}
    }
}
try{
    Boot
    (Id Composer).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('세 가지 가설을 조사해줘.')
    Click (Id SendButton)
    WaitFor 'public delegation' {(Names Transcript) -contains '분담 계획'}
    Click (Button Transcript '작업 상세*')
    WaitFor 'parallel workers in details' {(Names DetailScroll) -match 'alpha'}
    Click (Id DetailsButton)
    Release 'alpha.release'
    WaitFor 'early report link while other jobs are still running' {Button Transcript 'alpha*보고 보기'}
    WaitFor 'inline result summary' {(Names Transcript) -contains 'evidence-alpha'}
    Click (Button Transcript 'alpha*보고 보기')
    WaitFor 'early report body in details' {(Names DetailScroll) -contains 'evidence-alpha'}
    Release 'release'
    CheckFinal
    $savedTitle=(Id ChatTitle).Current.Name
    StopFixture
    Boot
    if((Id ChatTitle).Current.Name -ne $savedTitle){
        $row=(Id ThreadList).FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)) |
            Where-Object {$_.Current.Name -eq $savedTitle -or $_.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($type::NameProperty,$savedTitle))} | Select-Object -First 1
        $row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    CheckFinal
    Write-Output 'PASS early worker result, parallel session details, success and failure drill-down, coordinator judgment and saved chat'
}finally{Release 'release';StopFixture}
