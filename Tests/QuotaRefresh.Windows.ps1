# Run with the published Orche.exe and the built Workbench.Tests.exe fixture.
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $FixturePath
)
$ErrorActionPreference='Stop'
$root=[IO.Directory]::CreateTempSubdirectory('orche-quota-timer-').FullName
$app=(Resolve-Path -LiteralPath $AppPath).Path
$fixture=(Resolve-Path -LiteralPath $FixturePath).Path
$start=[Diagnostics.ProcessStartInfo]::new($app)
$start.UseShellExecute=$false
$start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
$start.Environment['NEON_WORKBENCH_STATE']=Join-Path $root 'state'
$start.Environment['NEON_WORKBENCH_AGY']=$fixture
$start.Environment['NEON_WORKBENCH_CODEX']=$fixture
$start.Environment['ORCHE_QUOTA_FIXTURE']=$root
$start.Environment['ORCHE_TEST_QUOTA_INTERVAL_SECONDS']='10'

function Read-CallCount($provider) {
    $file=Join-Path $root ($provider+'.calls')
    if(Test-Path -LiteralPath $file){return @(Get-Content -LiteralPath $file).Count}
    return 0
}
function Wait-ForCalls($expected) {
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        $gemini=Read-CallCount 'gemini'
        $codex=Read-CallCount 'codex'
        if($gemini -eq $expected -and $codex -eq $expected){return}
        if($instance.HasExited -or $gemini -gt $expected -or $codex -gt $expected){break}
        Start-Sleep -Milliseconds 100
    } while($clock.Elapsed.TotalSeconds -lt 18)
    throw "Expected $expected quota reads per provider. Gemini=$gemini Codex=$codex ($root)"
}
$instance=[Diagnostics.Process]::Start($start)
try {
    Wait-ForCalls 1
    Wait-ForCalls 2
    Write-Output 'PASS startup and automatic refresh with a 10-second interval'
} finally {
    if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}
    $instance.Dispose()
}
