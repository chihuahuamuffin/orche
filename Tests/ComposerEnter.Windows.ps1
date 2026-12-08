# Run with PowerShell on Windows, a published Orche.exe, and the built Workbench.Tests.exe.
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $FixturePath
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root=[IO.Directory]::CreateTempSubdirectory('orche-ime-enter-').FullName
$project=[IO.Directory]::CreateDirectory((Join-Path $root 'project')).FullName
$fixture=(Resolve-Path -LiteralPath $FixturePath).Path
$start=[Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $AppPath).Path)
$start.UseShellExecute=$false
$start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Normal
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
Add-Type -AssemblyName System.Windows.Forms
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class ComposerKeyboard {
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32")] public static extern IntPtr GetKeyboardLayout(uint tid);
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr pid);
    [DllImport("user32")] public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32", CharSet=CharSet.Unicode)] public static extern IntPtr LoadKeyboardLayout(string name, uint flags);
    [DllImport("user32")] public static extern void keybd_event(byte key,byte scan,uint flags,UIntPtr extra);
}
"@
function TypeKeys($keys){
    if([ComposerKeyboard]::GetForegroundWindow() -ne $instance.MainWindowHandle){throw 'Test window does not have keyboard focus.'}
    [Windows.Forms.SendKeys]::SendWait($keys)
}
function Draft{(ById 'Composer').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value}
$instance=[Diagnostics.Process]::Start($start)
try{
    WaitFor 'window' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
    $window=$type::FromHandle($instance.MainWindowHandle)
    WaitFor 'composer' {ById 'Composer'}
    $hwnd=$instance.MainWindowHandle
    [void][ComposerKeyboard]::SetForegroundWindow($hwnd)
    (ById 'Composer').SetFocus()
    WaitFor 'isolated window has keyboard focus' {[ComposerKeyboard]::GetForegroundWindow() -eq $hwnd}
    $layout=[ComposerKeyboard]::LoadKeyboardLayout('00000412',0)
    [void][ComposerKeyboard]::SendMessage($hwnd,0x50,[IntPtr]::Zero,$layout)
    $tid=[ComposerKeyboard]::GetWindowThreadProcessId($hwnd,[IntPtr]::Zero)
    WaitFor 'Korean keyboard layout' {([ComposerKeyboard]::GetKeyboardLayout($tid).ToInt64() -band 65535) -eq 0x412}
    TypeKeys 'gks'
    if((Draft) -eq 'gks'){
        SetDraft ''
        [ComposerKeyboard]::keybd_event(0x15,0,0,[UIntPtr]::Zero)
        [ComposerKeyboard]::keybd_event(0x15,0,2,[UIntPtr]::Zero)
        TypeKeys 'gks'
    }
    WaitFor 'Korean composing input' {(Draft) -eq '한'}
    TypeKeys '+{ENTER}'
    WaitFor 'Shift+Enter inserts a newline' {(Draft) -match '^한[\r\n]+$'}
    TypeKeys 'rmf'
    WaitFor 'composed final syllable' {(Draft) -match '^한[\r\n]+글$'}
    TypeKeys '{ENTER}'
    WaitFor 'one Enter sends complete draft' {(Draft) -eq '' -and (ByName '분담 계획')}
    $bodyText=$window.FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::ControlTypeProperty,[Windows.Automation.ControlType]::Text)) | Where-Object {$_.Current.Name -match '^한[\r\n]+글$'}
    if(@($bodyText).Count -ne 1){throw 'Expected one user message with both complete syllables.'}
    Write-Output 'PASS Korean IME, Shift+Enter and single submission'
}finally{
    [IO.File]::WriteAllText((Join-Path $root 'release'),'go')
    if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}
    $instance.Dispose()
}
