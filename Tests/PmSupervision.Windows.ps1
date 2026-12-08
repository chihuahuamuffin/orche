# Run with PowerShell on Windows, a published Orche.exe, and the built Workbench.Tests.exe.
param(
    [Parameter(Mandatory)][string] $AppPath,
    [Parameter(Mandatory)][string] $FixturePath,
    [switch] $ApprovalInboxOnly,
    [switch] $ApprovalChatOnly,
    [switch] $DelegationOnly,
    [switch] $ProjectApprovalOnly,
    [switch] $SessionLinksOnly,
    [switch] $ResumeReplyOnly,
    [switch] $QuietCheckOnly,
    [switch] $CompletionOnly,
    [switch] $EventOnly,
    [switch] $LeaderDecisionOnly,
    [switch] $InterruptedOnly,
    [switch] $UnreadNavigationOnly,
    [switch] $MarkReadOnly,
    [switch] $MirrorOnly,
    [switch] $DirectActionOnly,
    [switch] $CombinedOnly,
    [switch] $ReportOnly
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root=[IO.Directory]::CreateTempSubdirectory('orche-pm-').FullName
$project=[IO.Directory]::CreateDirectory((Join-Path $root 'project')).FullName
$fixture=(Resolve-Path -LiteralPath $FixturePath).Path
$start=[Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $AppPath).Path)
$start.UseShellExecute=$false
$start.WindowStyle=if($EventOnly -or $MarkReadOnly -or $MirrorOnly){[Diagnostics.ProcessWindowStyle]::Normal}else{[Diagnostics.ProcessWindowStyle]::Hidden}
$start.ArgumentList.Add('--project');$start.ArgumentList.Add($project)
$start.Environment['NEON_WORKBENCH_STATE']=Join-Path $root 'state'
$start.Environment['NEON_WORKBENCH_AGY']=$start.Environment['NEON_WORKBENCH_CODEX']=$fixture
$start.Environment['ORCHE_QUOTA_FIXTURE']=$start.Environment['ORCHE_TEST_STATE']=$root
$start.Environment['ORCHE_TEST_SCENARIO']='pm-board'
$start.Environment['ORCHE_TEST_GATE']='1'
if($CombinedOnly){$start.Environment['ORCHE_COMBINED_P4']='1'}
if($LeaderDecisionOnly){$start.Environment['ORCHE_LEADER_REDIRECT_TEST']='1'}
if($LeaderDecisionOnly -or $EventOnly -or $DelegationOnly){$start.Environment['ORCHE_TEST_PM_ASK']='1'}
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
function EventKey($kind,$read){
    $check=[Diagnostics.ProcessStartInfo]::new($fixture)
    $check.CreateNoWindow=$true
    $check.UseShellExecute=$false
    $check.RedirectStandardOutput=$check.RedirectStandardError=$true
    foreach($arg in '--pm-event-state',(Join-Path $root 'state'),$kind,$read){$check.ArgumentList.Add($arg)}
    $proc=[Diagnostics.Process]::Start($check)
    $key=$proc.StandardOutput.ReadToEnd().Trim()
    $proc.WaitForExit()
    if($proc.ExitCode -eq 0){$key}
    $proc.Dispose()
}
function RingCount{
    (ById 'ThreadList').FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::AutomationIdProperty,'SessionActivityRing')).Count
}
if($MirrorOnly){& $fixture --mirror-fixture (Join-Path $root 'state') $project}
if($UnreadNavigationOnly -or $MarkReadOnly){
    & $fixture --unread-nav-fixture (Join-Path $root 'state') $project
    if($LASTEXITCODE){throw 'unread navigation fixture failed'}
}
if($InterruptedOnly){
    & $fixture --pm-interrupted-fixture (Join-Path $root 'state') $project
    if($LASTEXITCODE){throw 'interrupted session fixture failed'}
}
if($SessionLinksOnly -or $ResumeReplyOnly -or $QuietCheckOnly){
    & $fixture --pm-links-fixture (Join-Path $root 'state') $project
    if($LASTEXITCODE){throw 'session fixture failed'}
}
if($ResumeReplyOnly){& $fixture --pm-fill-queue-fixture (Join-Path $root 'state')}
if($QuietCheckOnly){& $fixture --pm-overdue-fixture (Join-Path $root 'state')}
$instance=[Diagnostics.Process]::Start($start)
try{
    WaitFor 'window' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
    $window=$type::FromHandle($instance.MainWindowHandle)
    WaitFor 'composer' {ById 'Composer'}

    if($DirectActionOnly){
        SetDraft '세 가지 가설을 조사해줘.'
        Click (ById 'SendButton')
        WaitFor 'child run started' {(ById 'StopButton').Current.IsEnabled}
        SetDraft '진행 중인 조사 범위를 유지해'
        Click (ById 'SendButton')
        WaitFor 'follow-up accepted in child' {ByName '진행 중인 조사 범위를 유지해'}
        Click (ById 'StopButton')
        WaitFor 'own stop recorded quietly' {EventKey '사용자 중지' 'read'}
        SetDraft '마저 진행 좀 해'
        Click (ById 'SendButton')
        WaitFor 'immediate resume recorded quietly' {EventKey '작업 재개' 'read'}
        if((EventKey '작업 재개' 'read') -ne ((EventKey '사용자 중지' 'read')+'/resume')){throw 'resume did not reference the stop'}
        if((EventKey '사용자 지시' 'read') -or (EventKey '사용자 지시' 'unread')){throw 'instruction copied into PM'}
        Write-Output 'PASS direct child input resumes the stopped run without a PM instruction echo'
        return
    }
    if($MirrorOnly -or $MarkReadOnly){
        Add-Type @'
using System;
using System.Drawing;
using System.Runtime.InteropServices;
public class RowMenuTest {
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr hwnd,uint type);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int ht,uint flags);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,uint dx,uint dy,uint data,UIntPtr extra);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    public static void Open(IntPtr window, int x, int y, bool contextMenu=true) {
        GetCursorPos(out var old);
        try {
            SetWindowPos(window,(IntPtr)(-1),0,0,0,0,3);
            SetForegroundWindow(window);
            if(GetAncestor(WindowFromPoint(new Point(x,y)),2)!=window)throw new Exception("Wrong test window");
            if(!SetCursorPos(x,y))throw new Exception("Cannot position test pointer");
            System.Threading.Thread.Sleep(120);
            GetCursorPos(out var actual);
            if(actual!=new Point(x,y))throw new Exception("Pointer did not reach PM row: "+actual);
            mouse_event(contextMenu?8u:2u,0,0,0,UIntPtr.Zero);System.Threading.Thread.Sleep(100);
            mouse_event(contextMenu?16u:4u,0,0,0,UIntPtr.Zero);System.Threading.Thread.Sleep(350);
        } finally {SetCursorPos(old.X,old.Y);}
    }
}
'@
    }
    if($MirrorOnly){
        WaitFor 'source conversation displayed' {(ById 'ChatTitle').Current.Name -eq '스크롤 검증'}
        $point=(ById 'Composer').Current.BoundingRectangle
        [RowMenuTest]::Open($instance.MainWindowHandle,[int]($point.Left+12),[int]($point.Top+10),$false)
        WaitFor 'source seen clears matching PM report only' {(EventKey '작업 완료' 'read') -and (EventKey '독립 보고' 'unread')}
        Write-Output 'PASS reading the child report clears its PM mirror and preserves unrelated unread reports'
        return
    }
    if($MarkReadOnly){
        # Keep the PM off screen while clearing its unread reports from the sidebar.
        Click (ByName 'project 새 대화')
        WaitFor 'other session open' {(ById 'ChatTitle').Current.Name -ne '프로젝트 PM'}
        $row=(ById 'ThreadList').FindFirst($scope,[Windows.Automation.PropertyCondition]::new($type::NameProperty,'프로젝트 PM'))
        $rect=$row.Current.BoundingRectangle
        if(!$row -or $rect.Width -lt 1){throw 'PM sidebar row missing'}
        Write-Output ("Sidebar PM bounds: "+$rect)
        [RowMenuTest]::Open($instance.MainWindowHandle,[int]($rect.Left+5),[int]($rect.Top+$rect.Height/2))
        $menuCondition=[Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new($type::ProcessIdProperty,$instance.Id),
            [Windows.Automation.PropertyCondition]::new($type::NameProperty,'읽음으로 처리'))
        WaitFor 'session context menu' {$type::RootElement.FindFirst($scope,$menuCondition)}
        Click ($type::RootElement.FindFirst($scope,$menuCondition))
        WaitFor 'sidebar unread cleared without opening PM' {!(ById 'UnreadResult') -or (ById 'UnreadResult').Current.IsOffscreen}
        if((ById 'ChatTitle').Current.Name -eq '프로젝트 PM'){throw 'mark read navigated to PM'}
        & $fixture --check-mark-read (Join-Path $root 'state')
        if($LASTEXITCODE){throw 'persisted unread state was not cleared'}
        Write-Output 'PASS sidebar context menu cleared session and report flags without switching sessions'
        return
    }

    if($UnreadNavigationOnly){
        function AtReadingPosition($name){
            $item=ByName $name
            if(!$item){return $false}
            $offset=$item.Current.BoundingRectangle.Top-(ById 'ChatScroll').Current.BoundingRectangle.Top
            return $offset -ge 0 -and $offset -lt 160 -and !$item.Current.IsOffscreen
        }
        WaitFor 'first unread in viewport' {AtReadingPosition '진척 보고 20'}
        WaitFor 'boundary visible' {$line=ByName '여기부터 새 메시지';$line -and !$line.Current.IsOffscreen}
        $before=(ByName '진척 보고 20').Current.BoundingRectangle.Top
        WaitFor 'scheduled report appended while reading' {$window.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.Current.Name -like '*스크롤 유지 확인*'}}
        WaitFor 'same reading position after append' {[Math]::Abs((ByName '진척 보고 20').Current.BoundingRectangle.Top-$before) -lt 3}
        WaitFor 'independent latest and unread actions' {(ById 'LatestMessageButton') -and (ById 'UnreadMessageButton')}
        Click (ById 'LatestMessageButton')
        WaitFor 'latest skips outstanding unread and reaches bottom' {
            (ById 'ChatScroll').GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern).Current.VerticalScrollPercent -ge 99.99
        }
        # A background window may still count the first report as unread.
        Click (ById 'UnreadMessageButton')
        WaitFor 'jumped back to an unread report' {(AtReadingPosition '진척 보고 20') -or (AtReadingPosition '진척 보고 60')}
        if(AtReadingPosition '진척 보고 20'){Click (ById 'UnreadMessageButton')}
        WaitFor 'next updated report in viewport' {AtReadingPosition '진척 보고 60'}
        WaitFor 'update marker visible' {$window.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.Current.Name -like '(* 갱신)' -and !$_.Current.IsOffscreen}}
        Write-Output 'PASS first unread viewport, divider, next unread jump and inline update label'
        return
    }
    if($InterruptedOnly){
        Click (ByName '프로젝트 PM 열기')
        WaitFor 'PM reports recovered interruption' {$window.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.Current.Name -like '*복구 확인 완료*'}}
        $key=& $fixture --pm-event-state (Join-Path $root 'state') '작업 완료' 'read' 2>$null
        if($key -ne 'interrupted-test-run'){$key=& $fixture --pm-event-state (Join-Path $root 'state') '작업 완료' 'unread'}
        if($key -ne 'interrupted-test-run'){throw 'completion did not update interrupted run'}
        Write-Output 'PASS interrupted PM child automatically resumed and completed in the original report'
        return
    }
    if($LeaderDecisionOnly){
        SetDraft '승인경로테스트'
        Click (ById 'SendButton')
        WaitFor 'pending permission' {ByName '거절'}
        WaitFor 'leader alternative applied' {(ById 'ChatStatus').Current.Name -eq '완료'}
        WaitFor 'child leader decision and copy button' {(ByName 'Gemini 4 Neon') -and (ByName '세션 리더') -and (ById 'CopyApprovalReason')}
        Click (ById 'CopyApprovalReason')
        $childReason=Get-Clipboard -Raw
        if([string]::IsNullOrWhiteSpace($childReason)){throw 'empty decision reason'}
        Click (ByName '프로젝트 PM 열기')
        WaitFor 'leader identified in PM report' {(ByName 'Gemini 4 Neon') -and (ByName '세션 리더')}
        Click (ById 'CopyApprovalReason')
        WaitFor 'same reason copied in PM and child' {(Get-Clipboard -Raw) -ceq $childReason}
        $original=ByName '원래 승인 요청'
        $original.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        WaitFor 'original command visible' {$window.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.Current.Name -like '*"command"*'}}
        $items=$window.FindAll($scope,[Windows.Automation.PropertyCondition]::new($type::NameProperty,'원래 승인 요청'))
        if(@($items | Where-Object {$_.GetSupportedPatterns().ProgrammaticName -contains 'ExpandCollapsePatternIdentifiers.Pattern'}).Count -ne 1){throw 'duplicate approval expander'}
        Write-Output 'PASS leader decision and original permission shown in one report'
        return
    }
    if($EventOnly){
        SetDraft '위임동작테스트'
        Click (ById 'SendButton')
        WaitFor 'approval available' {ByName '거절'}
        WaitFor 'approval immediately reported unread' {EventKey '승인 대기' 'unread'}
        $initial=EventKey '승인 대기' 'unread'
        Click (ByName '프로젝트 PM 열기')
        WaitFor 'PM chat displayed' {(ById 'ChatTitle').Current.Name -eq '프로젝트 PM'}
        (ById 'Composer').SetFocus()
        $null=(New-Object -ComObject WScript.Shell).AppActivate($instance.Id)
        Add-Type 'using System.Runtime.InteropServices; public class ReportFocus { [DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow(); }'
        $expected=if([ReportFocus]::GetForegroundWindow() -eq $instance.MainWindowHandle){'read'}else{'unread'}
        WaitFor "PM report is $expected for current window activation" {(EventKey '승인 대기' $expected) -or (EventKey '확인 필요' $expected)}
        SetDraft '앞으로 이런 건 알아서 승인해'
        Click (ById 'SendButton')
        WaitFor 'decision updated original report' {((EventKey 'PM 승인' 'read') -eq $initial) -or ((EventKey 'PM 승인' 'unread') -eq $initial)}
        WaitFor 'PM decision role' {(ByName 'Gemini 4 Neon') -and (ByName '프로젝트 PM')}
        WaitFor 'original request retained' {ByName '원래 승인 요청'}
        Write-Output "PASS pending report, activation-dependent read state ($expected), original report updated on PM approval"
        return
    }
    if($CompletionOnly){
        SetDraft '복구 경로로 재시도'
        Click (ById 'SendButton')
        WaitFor 'ordinary conversation completed' {(ById 'ChatStatus').Current.Name -eq '완료'}
        $childTitle=(ById 'ChatTitle').Current.Name
        Click (ByName '프로젝트 PM 열기')
        WaitFor 'completion includes result excerpt' {$window.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.Current.Name -like '*복구 확인 완료*'}}
        Click (ByName ($childTitle+' 세션 열기'))
        WaitFor 'completion opens original session' {(ById 'ChatTitle').Current.Name -eq $childTitle -and (ByName '복구 확인 완료')}
        Write-Output 'PASS ordinary session reports completion before first PM visit and inline link opens source'
        return
    }
    if($ProjectApprovalOnly){
        SetDraft '위임동작테스트'
        Click (ById 'SendButton')
        WaitFor 'unresolved command' {ByName '거절'}
        Click (ByName '프로젝트 PM 열기')
        Click (ById 'PmDutiesTab')
        Click (ById 'PmDelegateApprovals')
        WaitFor 'pending command assessed' {ByName '자동 승인 기록 · 1건'}
        Click (ByName 'project 새 대화')
        SetDraft '위임범위테스트'
        Click (ById 'SendButton')
        Click (ByName '프로젝트 PM 열기')
        Click (ById 'PmDutiesTab')
        WaitFor 'different command assessed' {ByName '자동 승인 기록 · 2건'}
        Click (ById 'PmDelegateApprovals')
        WaitFor 'delegation disabled' {(ById 'PmDelegateApprovals').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq 'Off'}
        Write-Output 'PASS project-wide approval switch reviewed pending and different future command and disabled'
        return
    }
    if($QuietCheckOnly){
        Click (ByName '프로젝트 PM 열기')
        Click (ById 'PmBoardTab')
        WaitFor 'board inspection available' {ById 'PmLastReport'}
        (ById 'PmLastReport').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        WaitFor 'quiet periodic report on board' {ByName '정기 점검 완료'}
        Click (ById 'PmChatTab')
        if(ByName '정기 점검 완료'){throw 'unchanged automatic check appeared in chat'}
        Click (ById 'PmBoardTab')
        Click (ByName '지금 점검')
        Click (ById 'PmChatTab')
        WaitFor 'manual report delivered in chat' {ByName '프로젝트 점검 결과'}
        Write-Output 'PASS unchanged periodic check on board only and manual check in PM chat'
        return
    }
    if($ResumeReplyOnly){
        Click (ByName '프로젝트 PM 열기')
        Click (ByName '팝업 미종료 원인 파악 세션 열기')
        SetDraft '중단된 조사를 이어서 진행해'
        Click (ById 'SendButton')
        Click (ByName '프로젝트 PM 열기')
        WaitFor 'own resume is recorded without unread' {EventKey '재개 대기' 'read'}
        $queuedKey=EventKey '재개 대기' 'read'
        Click (ById 'PmChatTab')
        WaitFor 'resume reply linked to interrupted report' {
            $window.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.Current.Name -like '↳ 작업 중단*팝업 미종료*'}
        }
        $quote=ById 'PmReplyQuote'
        if($quote.Current.BoundingRectangle.Width -le 280){throw 'reply quote still width-capped'}
        WaitFor 'queued reply'  {ByName '팝업 미종료 원인 파악 · 사용자가 재개를 요청했습니다. 실행 순서를 기다립니다.'}
        Click (ById 'PmBoardTab')
        [IO.File]::WriteAllText((Join-Path $root 'release'),'')
        WaitFor 'delayed start updates the existing reply' {(EventKey '작업 재개' 'unread') -eq $queuedKey}
        Click (ById 'PmChatTab')
        WaitFor 'started reply'  {ByName '팝업 미종료 원인 파악 · 사용자의 요청으로 실행을 시작했습니다.'}
        if(ByName '팝업 미종료 원인 파악 · 사용자가 재개를 요청했습니다. 실행 순서를 기다립니다.'){throw 'obsolete queue reply remained'}
        Write-Output 'PASS child resume updates a reply to the original interrupted report'
        return
    }
    if($SessionLinksOnly){
        Click (ByName '프로젝트 PM 열기')
        WaitFor 'historic report links both mentioned sessions' {(ByName '팝업 미종료 원인 파악 세션 열기') -and (ByName 'KR 머지 범위 결정 세션 열기')}
        Click (ByName 'KR 머지 범위 결정 세션 열기')
        WaitFor 'opened actionable conversation' {ByName '서버 패킷 포함 여부를 결정해 주세요.'}
        Click (ByName '프로젝트 PM 열기')
        Click (ById 'PmBoardTab')
        WaitFor 'latest PM report' {ById 'PmLastReport'}
        (ById 'PmLastReport').GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        WaitFor 'structured board link without title in summary' {ByName 'KR 머지 범위 결정 세션 열기'}
        Click (ByName 'KR 머지 범위 결정 세션 열기')
        WaitFor 'board link opened target' {ByName '서버 패킷 포함 여부를 결정해 주세요.'}
        Click (ByName '프로젝트 PM 열기')
        Click (ById 'PmBoardTab')
        WaitFor 'long issue is truncated' {ByName '더 보기'}
        $transform=$window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
        foreach($width in 960,610){
            $transform.Resize($width,760)
            WaitFor "aligned board row at $width" {
                $badge=(ByName '미해결').Current.BoundingRectangle
                $title=(ByName 'KR 머지 범위 결정 세션 보기').Current.BoundingRectangle
                $resume=(ByName 'KR 머지 범위 결정 재개').Current.BoundingRectangle
                $fold=(ByName '더 보기').Current.BoundingRectangle
                $title.Width -gt 0 -and $badge.Right -le $title.Left+1 -and $title.Right -le $resume.Left+1 -and
                    $resume.Top -lt $title.Bottom -and $fold.Top -ge $resume.Bottom-1
            }
        }
        Click (ByName '더 보기')
        WaitFor 'expanded in place' {ByName '접기'}
        Click (ByName '접기')
        WaitFor 'collapsed in place' {ByName '더 보기'}
        Click (ByName '팝업 미종료 원인 파악 세션 보기')
        WaitFor 'paused conversation opened without resuming' {(ByName '팝업 중단 지점을 확인합니다.') -and (ById 'ChatStatus').Current.Name -eq '중지됨'}
        SetDraft '방금 중단된 이유를 설명해줘'
        Click (ById 'SendButton')
        WaitFor 'direct user request reached paused child' {(ById 'ChatTitle').Current.Name -eq '팝업 미종료 원인 파악' -and (ByName '방금 중단된 이유를 설명해줘')}
        Write-Output 'PASS report links, inline expansion, paused task navigation and direct child input'
        return
    }
    if($ReportOnly){
        Click (ByName '프로젝트 PM 열기')
        SetDraft '상시책임테스트'
        Click (ById 'SendButton')
        Click (ById 'PmDutiesTab')
        WaitFor 'existing responsibility' {ByName '책임 관리'}
        Click (ByName '책임 관리')
        WaitFor 'duty actions opened' {ByName '일회성 보고로 전환'}
        Click (ByName '일회성 보고로 전환')
        WaitFor 'conversion dialog' {ByName '전환'}
        Click (ByName '전환')
        WaitFor 'conversion removed duty' {!(ByName '일회성 보고로 전환')}
        Click (ById 'PmBoardTab')
        WaitFor 'converted schedule' {ByName '예약 취소'}
        Click (ByName '예약 취소')
        WaitFor 'cancelled' {!(ByName '예약 취소')}
        Click (ById 'PmChatTab')
        SetDraft '일회보고테스트 해당 작업 진척 이따 한번 보고해줘'
        Click (ById 'SendButton')
        Click (ById 'PmBoardTab')
        WaitFor 'one scheduled report' {ByName '예약 보고 · 1건'}
        $instance.Kill($true);$instance.WaitForExit();$instance.Dispose()
        & $fixture --pm-report-fixture due (Join-Path $root 'state')
        if($LASTEXITCODE){throw 'failed to seed overdue report'}
        $instance=[Diagnostics.Process]::Start($start)
        WaitFor 'reopened' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
        $window=$type::FromHandle($instance.MainWindowHandle)
        WaitFor 'delivered and removed' {& $fixture --pm-report-fixture check (Join-Path $root 'state') 2>$null; $LASTEXITCODE -eq 0}
        Start-Sleep -Seconds 4
        & $fixture --pm-report-fixture check (Join-Path $root 'state')
        if($LASTEXITCODE){throw 'report duplicated'}
        Write-Output 'PASS one-off report, 30 minute default, restart delivery, independence from inspection, no repeat'
        return
    }
    if($CombinedOnly){
        SetDraft '위임동작테스트'
        Click (ById 'SendButton')
        WaitFor 'first Perforce request pending' {ByName '거절'}
        Click (ByName '프로젝트 PM 열기')
        SetDraft '퍼포스 조회 허용할거고 이후로는 자동 승인해.'
        Click (ById 'SendButton')
        WaitFor 'current decision received' {@(Get-ChildItem $root -Filter '*.approval-receipt').Count -eq 1}
        Click (ByName 'project 새 대화')
        SetDraft '위임동작테스트'
        Click (ById 'SendButton')
        WaitFor 'next file approved by project delegation' {@(Get-ChildItem $root -Filter '*.approval-receipt').Count -eq 2}
        Click (ByName '프로젝트 PM 열기')
        Click (ById 'PmDutiesTab')
        WaitFor 'future decision audited' {(ByName '자동 승인 기록 · 1건') -and (ByName '위임 끄기')}
        Write-Output 'PASS original Korean message resolves current request and delegates next Perforce query'
        return
    }
    if($DelegationOnly){
        SetDraft '위임동작테스트'
        Click (ById 'SendButton')
        WaitFor 'permission awaiting decision' {ByName '거절'}
        Click (ByName '프로젝트 PM 열기')
        SetDraft '앞으로 이런 건 알아서 승인해'
        Click (ById 'SendButton')
        Click (ById 'PmDutiesTab')
        WaitFor 'delegation persisted' {ByName '위임 끄기'}
        WaitFor 'PM approved and logged a decision' {ByName '자동 승인 기록 · 1건'}
        Click (ByName 'project 새 대화')
        SetDraft '위임동작테스트'
        Click (ById 'SendButton')
        WaitFor 'future permission reached worker' {@(Get-ChildItem -LiteralPath $root -Filter '*.approval-receipt').Count -ge 2}
        Click (ByName '프로젝트 PM 열기')
        Click (ById 'PmDutiesTab')
        WaitFor 'second approval logged' {ByName '자동 승인 기록 · 2건'}
        Click (ByName 'project 새 대화')
        SetDraft '위임범위테스트'
        Click (ById 'SendButton')
        WaitFor 'different command is pending' {ByName '거절'}
        Click (ByName '프로젝트 PM 열기')
        Click (ById 'PmBoardTab')
        WaitFor 'PM asks on mismatch' {ByName '등록된 승인 범위와 다른 명령입니다.'}
        Click (ByName '거절')
        Click (ById 'PmDutiesTab')
        WaitFor 'mismatch did not produce approval' {ByName '자동 승인 기록 · 2건'}
        [IO.File]::WriteAllText((Join-Path $root 'prefer-alternative'),'1')
        Click (ByName 'project 새 대화')
        SetDraft '승인경로테스트'
        Click (ById 'SendButton')
        Click (ByName '프로젝트 PM 열기')
        Click (ById 'PmBoardTab')
        WaitFor 'PM declines once then refers repeated request to the user' {ByName '대안을 전달한 뒤 같은 범위의 권한 요청이 다시 들어왔습니다. 사용자 결정을 기다립니다.'}
        Click (ByName '거절')
        WaitFor 'repeated request removed' {!(ByName '승인 대기 · 1건')}
        Click (ById 'PmDutiesTab')
        WaitFor 'redirect did not grant permission' {ByName '자동 승인 기록 · 2건'}
        Click (ByName '위임 끄기')
        $instance.Kill($true);$instance.WaitForExit();$instance.Dispose()
        $instance=[Diagnostics.Process]::Start($start)
        WaitFor 'reopened' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
        $window=$type::FromHandle($instance.MainWindowHandle)
        WaitFor 'open PM after restart' {
            if((ById 'ChatTitle').Current.Name -eq '프로젝트 PM'){return $true}
            $open=ByName '프로젝트 PM 열기'
            if($open){try{Click $open}catch [System.Management.Automation.MethodInvocationException]{}}
            return $false
        }
        WaitFor 'duties tab ready' {ById 'PmDutiesTab'}
        Click (ById 'PmDutiesTab')
        WaitFor 'disabled delegation and audit persisted' {(ByName '위임 켜기') -and (ByName '자동 승인 기록 · 2건')}
        Write-Output 'PASS live delegation, future matching approval, worker receipt, disabling and restart audit'
        return
    }
    if($ApprovalInboxOnly -or $ApprovalChatOnly){
        foreach($suffix in 'A','B'){
            Click (ByName 'project 새 대화')
            SetDraft "승인경로테스트 $suffix"
            Click (ById 'SendButton')
            WaitFor "worker $suffix requests approval" {ByName '거절'}
        }
        Click (ByName '프로젝트 PM 열기')
        WaitFor 'two sessions need attention' {(ById 'PmBoardTab').Current.Name -eq '작업 보드 · 확인 필요 2개 세션'}
        if($ApprovalChatOnly){
            SetDraft '승인해'
            Click (ById 'SendButton')
            WaitFor 'ambiguous command lists live request IDs' {(ById 'PmApprovalReceipt').Current.Name -match '요청 [0-9a-f]{32} 승인해'}
            $command=[regex]::Match((ById 'PmApprovalReceipt').Current.Name,'요청 [0-9a-f]{32} 승인해').Value
            SetDraft $command
            Click (ById 'SendButton')
            WaitFor 'one decision delivered' {(ById 'PmBoardTab').Current.Name -eq '작업 보드 · 확인 필요 1개 세션'}
            SetDraft '거절해'
            Click (ById 'SendButton')
            WaitFor 'last decision delivered' {(ById 'PmBoardTab').Current.Name -eq '작업 보드'}
            Write-Output 'PASS ambiguous PM chat command disambiguated; one ID accepted and remaining request declined'
            return
        }
        Click (ById 'PmBoardTab')
        WaitFor 'both live requests visible' {ByName '승인 대기 · 2건'}
        Click (ByName '승인')
        WaitFor 'only the remaining request is visible' {ByName '승인 대기 · 1건'}
        Click (ByName '거절')
        WaitFor 'last request cleared' {!(ByName '승인 대기 · 1건')}
        Write-Output 'PASS two concurrent session approvals collected, accepted and declined from the project board'
        return
    }
    Click (ByName '프로젝트 PM 열기')
    WaitFor 'PM ready' {ById 'PmDutiesTab'}

    SetDraft '상시책임테스트'
    Click (ById 'SendButton')
    Click (ByName '상시 책임')
    WaitFor 'duty shown' {ByName '프레임 확인'}
    Click (ByName '일시중단')
    WaitFor 'duty paused' {ByName '프레임 확인 · 일시중단'}
    Click (ByName '재개')
    Click (ByName '작업 보드')
    Click (ByName '지금 점검')
    WaitFor 'manual inspection result' {(ByName '지금 점검') -and (ByName '진행 중  1')}
    WaitFor 'duty issued a one-off task' {ByName '진행 중  1'}
    WaitFor 'invoke the refreshed inspection button' {
        $button=ByName '지금 점검'
        if(!$button -or !$button.Current.IsEnabled){return $false}
        try {Click $button;return $true} catch [System.Management.Automation.MethodInvocationException]{return $false}
    }
    WaitFor 'repeat check kept one active task' {(ByName '지금 점검') -and (ByName '진행 중  1') -and (ByName '대기열  0')}
    Click (ByName '프레임 확인 일시중단')
    WaitFor 'user paused the one-off' {ByName '프레임 확인 재개'}
    Click (ByName '상시 책임')
    WaitFor 'assessment displayed' {($window.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | Where-Object {$_.Current.Name -match '확인 조건 평가'})}
    Click (ByName '일시중단')
    Click (ByName '작업 보드')
    Click (ByName 'project 새 대화')
    SetDraft '강제실패점검'
    Click (ById 'SendButton')
    WaitFor 'event automatically recovered same ordinary session' {(ById 'ChatStatus').Current.Name -eq '완료' -and (ByName '복구 확인 완료')}
    Click (ByName 'project 새 대화')
    SetDraft '승인경로테스트'
    Click (ById 'SendButton')
    WaitFor 'PM redirects pending approval with feedback' {(ById 'ChatStatus').Current.Name -eq '완료' -and (ByName '승인 없이 대안 전달 확인')}
    Click (ByName '프로젝트 PM 열기')
    Click (ByName '상시 책임')
    WaitFor 'duty remained paused' {ByName '프레임 확인 · 일시중단'}
    $instance.Kill($true);$instance.WaitForExit();$instance.Dispose()
    & $fixture --pm-overdue-fixture (Join-Path $root 'state')
    if($LASTEXITCODE -ne 0){throw 'could not seed overdue scheduled check'}
    $instance=[Diagnostics.Process]::Start($start)
    WaitFor 'reopened window' {$instance.Refresh();$instance.MainWindowHandle -ne 0}
    $window=$type::FromHandle($instance.MainWindowHandle)
    WaitFor 'project available' {ByName '프로젝트 PM 열기'}
    Click (ByName '프로젝트 PM 열기')
    WaitFor 'scheduled catch-up after restart' {ByName '정기 점검 완료'}
    Click (ByName '상시 책임')
    WaitFor 'duty pause persisted' {ByName '프레임 확인 · 일시중단'}
    Write-Output 'PASS actual WinUI duty creation, pause/resume, manual assessment and event-triggered same-session recovery'
}finally{
    [IO.File]::WriteAllText((Join-Path $root 'release'),'go')
    if(!$instance.HasExited){$instance.Kill($true);$instance.WaitForExit()}
    $instance.Dispose()
}
