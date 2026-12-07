# Run under PowerShell -STA with a published app and the local test provider.
param([Parameter(Mandatory)][string]$AppPath,[Parameter(Mandatory)][string]$FixturePath,[switch]$CheckOld,[switch]$LayoutOnly)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Windows.Forms
# OLE clipboard proxies may lose their contents as soon as the app takes ownership.
# Duplicate each native format while the original owner is still available.
Add-Type @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
public sealed class ReportTestClipboard {
    [DllImport("user32")] static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32")] static extern bool CloseClipboard();
    [DllImport("user32")] static extern bool EmptyClipboard();
    [DllImport("user32")] static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32")] static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32")] static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("ole32")] static extern IntPtr OleDuplicateData(IntPtr source, ushort format, uint flags);
    readonly Dictionary<uint,IntPtr> copies = new Dictionary<uint,IntPtr>();
    static void Open(IntPtr owner) {
        for(int i=0;i<20;i++) { if(OpenClipboard(owner)) return; Thread.Sleep(25); }
        throw new InvalidOperationException("Clipboard busy");
    }
    public ReportTestClipboard(IntPtr owner) {
        Open(owner);
        try {
            for(uint f=EnumClipboardFormats(0); f!=0; f=EnumClipboardFormats(f)) {
                IntPtr data=GetClipboardData(f);
                IntPtr copy=data==IntPtr.Zero ? IntPtr.Zero : OleDuplicateData(data,checked((ushort)f),0);
                if(copy==IntPtr.Zero) throw new InvalidOperationException("Cannot preserve clipboard format "+f);
                copies.Add(f,copy);
            }
        } finally { CloseClipboard(); }
    }
    public void Restore(IntPtr owner) {
        Open(owner);
        try {
            if(!EmptyClipboard()) throw new InvalidOperationException("Cannot restore clipboard");
            foreach(var c in copies)
                if(SetClipboardData(c.Key,c.Value)==IntPtr.Zero) throw new InvalidOperationException("Cannot restore format "+c.Key);
        } finally { CloseClipboard(); }
    }
}
'@
$root=[IO.Directory]::CreateTempSubdirectory('orche-report-copy-').FullName
$project=[IO.Directory]::CreateDirectory((Join-Path $root 'project')).FullName
$state=[IO.Directory]::CreateDirectory((Join-Path $root 'state')).FullName
$handoff="    경로 C:\작업\Orche`r`n`t두 번째 줄  `r`n`r`n"
$fence=([string][char]96)*3
$source="앞 설명과 ${fence}inline${fence} 코드.`r`n`r`n${fence}text`r`n"+$handoff+$fence+"`r`n`r`n중간 설명`r`n`r`n~~~powershell`r`nGet-Date`r`n~~~`r`n`r`n마지막 설명"
$source+="`r`n`r`n[RunApplicationRange.ps1](file:///C:/Orche-Link-Test/missing/RunApplicationRange.ps1#L426) · "+([char]96)+"tools/DesktopCaptureControl/analyze.py"+([char]96)
$longBody=('1234567890'*50)+"`r`n"
$folded="${fence}text`r`n"+$longBody+$fence
$doc=@{Id='copy';Title='블록 복사';Status='완료';Project=$project;Messages=@(
    @{Author='나';Kind='요청';Text='인계해주세요.'}
    @{Author='Astra';Kind='작업 보고';Text=$source;Assignment='인계 문서 준비'}
    @{Author='Neon';Kind='직접 답변';Text=$source}
    @{Author='나';Kind='요청';Text='보고'}
    @{Author='Neon';Kind='최종 보고';Text=$folded}
)}
if($LayoutOnly){
    $longCell='줄이 바뀌어도 같은 셀에서 계속 읽을 수 있습니다. '*9
    $longItem='여러 줄에 걸쳐 읽는 번호 목록입니다. '*10
    $doc.Messages=@(@{Author='나';Kind='요청';Text='보고'},@{Author='Neon';Kind='최종 보고';Text=@"
| 파일 | 변경량 | 결과 |
| --- | ---: | --- |
| Alpha.cs | +14 | $longCell |
| Beta.cs | +2 | 통과 |

---

7. $longItem
8. 다음 항목
   - 내부 항목
"@})
}
$doc | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $root 'sample.json') -Encoding utf8
@'
import sqlite3,json,sys
from pathlib import Path
p=Path(sys.argv[1])
doc=json.loads((p/'sample.json').read_text(encoding='utf-8-sig'))
with sqlite3.connect(p/'state'/'workbench.db') as db:
    db.execute('create table chats(id text primary key, updated text not null, document text not null)')
    db.execute('insert into chats values(?,?,?)',('copy','2026-12-04',json.dumps(doc)))
'@ | python - $root
if($LASTEXITCODE){throw 'fixture preparation failed'}
$start=[Diagnostics.ProcessStartInfo]::new((Resolve-Path $AppPath).Path)
$start.UseShellExecute=$false
$start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
$start.ArgumentList.Add('--project');$start.ArgumentList.Add($project)
$start.Environment['NEON_WORKBENCH_STATE']=$state
$start.Environment['NEON_WORKBENCH_AGY']=$start.Environment['NEON_WORKBENCH_CODEX']=(Resolve-Path $FixturePath).Path
$start.Environment['ORCHE_QUOTA_FIXTURE']=$root
$type=[Windows.Automation.AutomationElement]
$scope=[Windows.Automation.TreeScope]::Descendants
function FindId($el,$id){$el.FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::AutomationIdProperty,$id))}
function FindName($el,$name){$el.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($type::NameProperty,$name))}
function Click($b){$b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()}
function WaitFor([scriptblock]$check,$label){
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do{if(&$check){return};Start-Sleep -Milliseconds 80}while(!$instance.HasExited -and $clock.Elapsed.TotalSeconds -lt 12)
    throw "Failed: $label"
}
function CheckCopy($button,$expected){
    if(!$button){throw 'missing copy button'}
    Click $button
    WaitFor { [Windows.Forms.Clipboard]::GetText() -ceq $expected } 'clipboard payload including whitespace'
}
$instance=[Diagnostics.Process]::Start($start)
$oldClipboard=$null
$owner=$null
try{
    WaitFor {$instance.Refresh();$instance.MainWindowHandle -ne 0} 'Orche window'
    $window=$type::FromHandle($instance.MainWindowHandle)
    WaitFor { FindName $window '응답 전문 복사' } 'whole response copy'
    $main=@(FindId $window 'Transcript')[0]
    if($LayoutOnly){
        function Bounds($name){(FindName $main $name).Current.BoundingRectangle}
        WaitFor {(Bounds '내부 항목').Width -gt 0} 'structured report'
        $file=Bounds '파일';$amount=Bounds '변경량';$summary=Bounds '결과'
        $a=Bounds 'Alpha.cs';$b=Bounds 'Beta.cs';$cell=Bounds ($longCell.Trim())
        if($file.Left -ge $amount.Left -or $amount.Left -ge $summary.Left -or [Math]::Abs($a.Left-$b.Left) -gt 1 -or $cell.Height -le $a.Height -or $b.Top -lt $cell.Bottom){throw 'Table columns or wrapped row geometry incorrect'}
        $marker=Bounds '7.';$item=Bounds ($longItem.Trim());$next=Bounds '다음 항목';$nested=Bounds '내부 항목'
        if($marker.Width -le 0 -or $marker.Right -gt $item.Left -or $item.Height -le $next.Height -or [Math]::Abs($next.Left-$item.Left) -gt 1 -or $nested.Left -le $next.Left){throw "List bounds: marker=$marker item=$item next=$next nested=$nested"}
        $rule=Bounds '구분선'
        if($rule.Width -lt 50 -or $rule.Height -lt 1 -or $rule.Height -gt 3){throw 'Missing horizontal rule'}
        Write-Output 'PASS native table cell wrapping, aligned columns, horizontal rule, ordered hanging indent and nested list'
        return
    }
    if($CheckOld){
        if(@(FindId $main 'CopyReportBlock').Count){throw 'old app already has block copy'}
        Write-Output 'REPRO old app has whole-response copy and no block copy'
        return
    }
    $hyperlinks=$main.FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::ControlTypeProperty,[Windows.Automation.ControlType]::Hyperlink))
    if($hyperlinks.Count -lt 2){throw "Missing inline hyperlinks ($($hyperlinks.Count))"}
    if(($main.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object {$_.Current.Name}) -match 'file:///C:/Orche-Link-Test'){throw 'full URL in visible report'}
    $fileLink=FindName $main 'RunApplicationRange.ps1'
    if(!$fileLink -or !(FindName $main 'analyze.py')){throw 'Missing short file labels'}
    Click $fileLink
    WaitFor {(@(FindId $window 'Footer')[0]).Current.Name -like '링크를 열 수 없습니다*'} 'missing file feedback'
    $owner=[Windows.Forms.Form]::new()
    $oldClipboard=[ReportTestClipboard]::new($owner.Handle)
    $copies=@(FindId $main 'CopyReportBlock')
    if($copies.Count -ne 3){throw "expected two separate blocks and one folded block, found $($copies.Count)"}
    CheckCopy $copies[0] $handoff
    CheckCopy $copies[1] "Get-Date`r`n"
    CheckCopy $copies[2] $longBody
    $whole=@(FindId $main 'CopyReport')
    CheckCopy $whole[0] $source
    CheckCopy $whole[1] $folded
    Click (FindName $main '보고 전문 펼치기')
    CheckCopy (@(FindId $main 'CopyReportBlock')[2]) $longBody
    Click (FindName $main 'Astra · 보고 보기')
    WaitFor {@(FindId $window 'DetailScroll').Count -gt 0} 'worker detail panel'
    $side=@(FindId $window 'DetailScroll')[0]
    CheckCopy (@(FindId $side 'CopyReportBlock')[0]) $handoff
    CheckCopy (@(FindId $side 'CopyReport')[0]) $source
    Write-Output 'PASS separate code and text blocks, inline code, full and folded copies, worker reports and exact clipboard text'
}finally{
    try{
        if($oldClipboard -and [Windows.Forms.Clipboard]::GetText() -cin @($source,$folded,$longBody,$handoff,"Get-Date`r`n")){
            $oldClipboard.Restore($owner.Handle)
        }
    }finally{
        if($owner){$owner.Dispose()}
        if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}
        $instance.Dispose()
    }
}
