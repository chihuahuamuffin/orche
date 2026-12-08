param([Parameter(Mandatory)][string]$AppPath,[Parameter(Mandatory)][string]$FixturePath)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$type=[Windows.Automation.AutomationElement]
$scope=[Windows.Automation.TreeScope]::Descendants
foreach($ordinary in @($true,$false)){
    $root=[IO.Directory]::CreateTempSubdirectory('orche-badges-').FullName
    $project=[IO.Directory]::CreateDirectory((Join-Path $root 'project')).FullName
    $other=[IO.Directory]::CreateDirectory((Join-Path $root 'other')).FullName
    $state=Join-Path $root 'state'
    $fixture=(Resolve-Path $FixturePath).Path
    $mode=if($ordinary){'--ordinary-badge-fixture'}else{'--mirror-fixture'}
    & $fixture $mode $state $project
    if($LASTEXITCODE){throw "Fixture failed"}
    $start=[Diagnostics.ProcessStartInfo]::new((Resolve-Path $AppPath).Path)
    $start.UseShellExecute=$false
    $start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
    $start.ArgumentList.Add('--project');$start.ArgumentList.Add($other)
    $start.Environment['NEON_WORKBENCH_STATE']=$state
    $start.Environment['ORCHE_QUOTA_FIXTURE']=$root
    $start.Environment['NEON_WORKBENCH_AGY']=$start.Environment['NEON_WORKBENCH_CODEX']=$fixture
    $instance=[Diagnostics.Process]::Start($start)
    try{
        $label=if($ordinary){'읽지 않은 새 메시지'}else{'읽지 않은 내 멘션'}
        $title=if($ordinary){'Orche *'}else{'Orche'}
        $deadline=[DateTime]::Now.AddSeconds(20)
        do{
            Start-Sleep -Milliseconds 150
            $instance.Refresh()
            if($instance.HasExited){throw 'App exited'}
            if($instance.MainWindowHandle -eq [IntPtr]::Zero){continue}
            $window=$type::FromHandle($instance.MainWindowHandle)
            $item=$window.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($type::NameProperty,$label))
            if($item -and $window.Current.Name -eq $title){break}
        }while([DateTime]::Now -lt $deadline)
        if(!$item -or $window.Current.Name -ne $title){throw "Expected $label and title '$title', got '$($window.Current.Name)'."}
        Write-Output "PASS sidebar '$label', window title '$title'"
    }finally{if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()};$instance.Dispose()}
}
