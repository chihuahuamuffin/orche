# Run under PowerShell -STA with a published app and the local test provider.
param([Parameter(Mandatory)][string]$AppPath,[Parameter(Mandatory)][string]$FixturePath,[switch]$CheckOld,[switch]$LayoutOnly,[switch]$LongPaste,[switch]$MessageTime,[switch]$LimitNotice,[switch]$DraftImage,[switch]$HoverImage)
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
if($LimitNotice){
    [IO.File]::WriteAllText((Join-Path $root 'empty-weekly'),'')
    $doc.Messages+=@{Author='실행기';Kind='오류';Text="지휘 단계에서 중단했습니다.`nAntigravity session/prompt: quota exceeded"}
    $doc.Messages+=@{Author='실행기';Kind='미해결 보고';Text='미해결 검증 기준: build-assembly-csharp, hierarchy-virtualization-review'}
}
if($MessageTime){
    $now=[DateTimeOffset]::Now
    $created=$now.AddHours(-3)
    $doc.Messages=@(
        @{Author='나';Kind='요청';Text='작성 시각 확인';Time=$now.AddMinutes(-3).ToString('o')}
        @{Author='실행기';Kind='승인 처리';Text='정렬 확인';Time=$now.ToString('o')}
        @{Author='Codex';Kind='직접 답변';Text='열 정렬 확인';Time=$now.ToString('o')}
        @{Author='Neon';Kind='직접 답변';Text='갱신된 답변';Time=$created.ToString('o');ReportUpdatedAt=$now.ToString('o')}
        @{Author='Neon';Kind='직접 답변';Text='한 시간 경계';Time=$now.AddMinutes(-60).AddSeconds(15).ToString('o')}
        @{Author='Neon';Kind='직접 답변';Text='어제 답변';Time=$now.AddDays(-1).ToString('o')}
    )
}
if($DraftImage){
    $file=Join-Path $root 'capture.png'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../Assets/Gemini.png') -Destination $file
    $doc.Draft='작성 중인 질문'
    $doc.DraftFiles=@(@{Name='capture.png';Path=$file;Mime='image/png'})
}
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
$start.WindowStyle=if($LongPaste -or $DraftImage){'Normal'}else{'Hidden'}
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
    if($DraftImage){
        WaitFor {@(FindId $window 'DraftImageThumbnail').Count} 'decoded draft thumbnail'
        $thumb=@(FindId $window 'DraftImageThumbnail')[0]
        if($HoverImage){
            Add-Type -Name HoverMouse -Namespace OrcheTest -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int height,uint flags);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(System.Drawing.Point p);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd,uint flags);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint flags,uint dx,uint dy,uint data,UIntPtr extra);
"@
            $hwnd=$instance.MainWindowHandle
            $area=[Windows.Forms.Screen]::PrimaryScreen.WorkingArea
            [void][OrcheTest.HoverMouse]::SetWindowPos($hwnd,[IntPtr](-1),$($area.Left+30),$($area.Top+30),[Math]::Min(1050,$area.Width),[Math]::Min(720,$area.Height),64)
            [void](New-Object -ComObject WScript.Shell).AppActivate($instance.Id)
            Start-Sleep -Milliseconds 500
            $old=[Windows.Forms.Cursor]::Position
            function MoveTo([int]$x,[int]$y){
                $point=[Drawing.Point]::new($x,$y)
                $screen=[Windows.Forms.SystemInformation]::VirtualScreen
                $dx=[uint32][Math]::Ceiling(($x-$screen.Left)*65536.0/$screen.Width)
                $dy=[uint32][Math]::Ceiling(($y-$screen.Top)*65536.0/$screen.Height)
                [OrcheTest.HoverMouse]::mouse_event(0xC001,$dx,$dy,0,[UIntPtr]::Zero)
                WaitFor {[Windows.Forms.Cursor]::Position -eq $point} "mouse arrival at $point"
                if([Windows.Forms.Cursor]::Position -ne $point -or [OrcheTest.HoverMouse]::GetAncestor([OrcheTest.HoverMouse]::WindowFromPoint($point),2) -ne $hwnd){throw "Pointer at $([Windows.Forms.Cursor]::Position), target $point, window $hwnd, hit $([OrcheTest.HoverMouse]::GetAncestor([OrcheTest.HoverMouse]::WindowFromPoint($point),2))"}
            }
            function CheckPointer($bounds){
                $position=[Windows.Forms.Cursor]::Position
                if(!$bounds.Contains($position.X,$position.Y) -or [OrcheTest.HoverMouse]::GetAncestor([OrcheTest.HoverMouse]::WindowFromPoint($position),2) -ne $hwnd){throw "Pointer left the target: $position, expected $bounds"}
            }
            try{
                $rect=$thumb.Current.BoundingRectangle
                MoveTo ($rect.Right+12) ($rect.Top+15)
                WaitFor {!(FindName $window 'capture.png 첨부 제거')} 'pointer outside thumbnail'
                MoveTo ($rect.Left+$rect.Width/2) ($rect.Top+$rect.Height/2)
                WaitFor {CheckPointer $rect; FindName $window 'capture.png 첨부 제거'} 'pointer over thumbnail'
                $button=(FindName $window 'capture.png 첨부 제거').Current.BoundingRectangle
                if(!$rect.Contains($button) -or $button.Left -lt $rect.Left+$rect.Width/2 -or $button.Top -gt $rect.Top+$rect.Height/2){throw 'Remove button outside top right'}
                MoveTo ($button.Left+$button.Width/2) ($button.Top+$button.Height/2)
                CheckPointer $button
                [OrcheTest.HoverMouse]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
                [OrcheTest.HoverMouse]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
                Write-Output "Physical mouse clicked upper-right remove button ($button) on thumbnail ($rect)"
            }finally{[Windows.Forms.Cursor]::Position=$old}
        }else{
            $thumb.SetFocus()
            WaitFor {FindName $window 'capture.png 첨부 제거'} 'keyboard reveal'
            Click (FindName $window 'capture.png 첨부 제거')
        }
        WaitFor {!(Test-Path -LiteralPath $file) -and !@(FindId $window 'DraftImageThumbnail').Count} 'removed draft attachment'
        $box=@(FindId $window 'Composer')[0].GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        if($box.Current.Value -ne '작성 중인 질문'){throw 'Draft text lost'}
        Write-Output 'PASS decoded image thumbnail, direct removal and draft preservation'
        return
    }
    if($LimitNotice){
        WaitFor {(@(FindId $window 'LeaderQuotaWarning')[0]).Current.Name -like '*주간 잔여 0%*초기화 예정*'} 'selected leader exhausted window'
        WaitFor {(FindName $main '검증 확인 필요') -and (FindName $main "완료 처리에 필요한 검증이 남아 있습니다.`nbuild-assembly-csharp, hierarchy-virtualization-review")} 'actual finish gate visible'
        WaitFor {FindName $main '지휘 모델 사용 한도'} 'provider quota error visible'
        Write-Output 'PASS separate leader quota warning and specific verification gate in the WinUI chat'
        return
    }
    if($MessageTime){
        $createdLabel=if($created.Date -eq $now.Date){$created.ToString('HH:mm')}else{'어제 '+$created.ToString('HH:mm')}
        $chat=$main
        $orche=(FindName $chat 'Orche').Current.BoundingRectangle
        $codex=(FindName $chat 'Codex').Current.BoundingRectangle
        $message=(FindName $chat '열 정렬 확인').Current.BoundingRectangle
        if($orche.Width -le 0 -or $codex.Width -le 0 -or $message.Width -le 0 -or [Math]::Abs($orche.Left-$codex.Left) -gt 1 -or [Math]::Abs($codex.Left-$message.Left) -gt 1){throw "Author column mismatch: $orche / $codex / $message"}
        $editedLabel='('+$now.ToString($(if($created.Date -eq $now.Date){'HH:mm'}else{'yyyy.MM.dd HH:mm'}))+' 갱신)'
        WaitFor {(FindName $main $createdLabel) -and (FindName $main $editedLabel)} 'creation and update timestamps'
        $a=(FindName $main $createdLabel).Current.BoundingRectangle
        $b=(FindName $main $editedLabel).Current.BoundingRectangle
        if($b.Left -lt $a.Right-1 -or [Math]::Abs($b.Top-$a.Top) -gt 2){throw 'Update timestamp should follow the creation time on the same line'}
        if(!(FindName $main ('어제 '+$now.ToString('HH:mm')))){throw 'missing previous-day label'}
        WaitFor {FindName $main '· 59분 전'} 'recent timestamp'
        $deadline=[DateTimeOffset]::Now.AddSeconds(20)
        while((FindName $main '· 59분 전') -and [DateTimeOffset]::Now -lt $deadline){Start-Sleep -Milliseconds 200}
        if(FindName $main '· 59분 전'){throw 'relative timestamp remained after one hour'}
        Write-Output 'PASS message timestamp, inline updated timestamp, yesterday and live expiry at 60 minutes'
        return
    }
    if($LongPaste){
        $owner=[Windows.Forms.Form]::new()
        $oldClipboard=[ReportTestClipboard]::new($owner.Handle)
        $composer=@(FindId $window 'Composer')[0]
        $value=$composer.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $value.SetValue('끝에서 찾을 값은?')
        if(!(New-Object -ComObject WScript.Shell).AppActivate($instance.Id)){throw 'fixture window not activated'}
        $composer.SetFocus()
        $pasteText=('가'*24000)+'END-PACKET'
        [Windows.Forms.Clipboard]::SetText($pasteText)
        $rect=$composer.Current.BoundingRectangle
        Add-Type @'
using System;
using System.Drawing;
using System.Runtime.InteropServices;
public class PasteMenuTest {
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd,uint type);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int ht,uint flags);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,uint dx,uint dy,uint data,UIntPtr extra);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    public static void Open(IntPtr window, int x, int y,bool context) {
        GetCursorPos(out var old);
        try {
            SetWindowPos(window,(IntPtr)(-1),0,0,0,0,3);
            SetForegroundWindow(window);
            if(GetAncestor(WindowFromPoint(new Point(x,y)),2)!=window)throw new Exception("Wrong test window");
            if(!SetCursorPos(x,y))throw new Exception("Cannot position test pointer");
            System.Threading.Thread.Sleep(120);
            GetCursorPos(out var actual);
            if(actual!=new Point(x,y))throw new Exception("Pointer did not reach PM row: "+actual);
            mouse_event(context?8u:2u,0,0,0,UIntPtr.Zero);System.Threading.Thread.Sleep(100);
            mouse_event(context?16u:4u,0,0,0,UIntPtr.Zero);System.Threading.Thread.Sleep(350);
        } finally {SetCursorPos(old.X,old.Y);}
    }
}
'@
        [PasteMenuTest]::Open($instance.MainWindowHandle,[int]($rect.Left+20),[int]($rect.Top+$rect.Height/2),$true)
        WaitFor {
            $nodes=$type::RootElement.FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::ProcessIdProperty,$instance.Id))
            $script:pasteItem=$nodes | Where-Object {$_.Current.Name -match '^(붙여넣기|Paste)(\s|$)' -and $_.Current.IsEnabled} | Select-Object -First 1
            $script:pasteItem
        } 'native paste command'
        Click $script:pasteItem
        WaitFor {FindName $window '붙여넣은 텍스트.txt'} 'attachment chip'
        if($value.Current.Value -cne '끝에서 찾을 값은?'){throw 'draft overwritten'}
        Click (FindName $window '붙여넣은 텍스트.txt')
        WaitFor {FindName $window '다음'} 'preview pagination'
        Click (FindName $window '다음')
        WaitFor {FindName $window 'END-PACKET'} 'last page of original'
        Click (FindName $window '첨부 제거')
        WaitFor {!(FindName $window '붙여넣은 텍스트.txt')} 'removed attachment'
        $pasteText=(1..80 | ForEach-Object {'줄'}) -join "`r`n"
        [Windows.Forms.Clipboard]::SetText($pasteText)
        $rect=$composer.Current.BoundingRectangle
        [PasteMenuTest]::Open($instance.MainWindowHandle,[int]($rect.Left+20),[int]($rect.Top+$rect.Height/2),$false)
        [Windows.Forms.SendKeys]::SendWait('^v')
        WaitFor {FindName $window '붙여넣은 텍스트.txt'} 'Ctrl+V at 80 lines'
        if($value.Current.Value -cne '끝에서 찾을 값은?'){throw '80-line paste overwrote question'}
        Write-Output 'PASS long clipboard paste preserves question, opens last page and removes draft attachment'
        return
    }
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
        if($oldClipboard -and [Windows.Forms.Clipboard]::GetText() -cin @($pasteText,$source,$folded,$longBody,$handoff,"Get-Date`r`n")){
            $oldClipboard.Restore($owner.Handle)
        }
    }finally{
        if($owner){$owner.Dispose()}
        if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}
        $instance.Dispose()
    }
}
