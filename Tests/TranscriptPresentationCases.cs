using LocalWorkbench.Core;
using static LocalWorkbench.Core.TranscriptPresentation;

internal static class TranscriptPresentationCases
{
    public static void Verify()
    {
        ChatLine Line(string kind, string author = "지휘자", string text = "") => new(author, kind, text);
        void Check(bool value, string label)
        {
            if (!value) throw new Exception("Transcript presentation: " + label);
        }

        foreach (var kind in new[] { "진행 중 지시", "지시 전달 보류",
            "기준 변경", "수정안 결정", "수정안 대체", "위임", "위임 · 검증" })
            Check(IsCoordinatorDecision(Line(kind)) && !IsCoordinatorDecision(Line(kind, "나"))
                && !IsCoordinatorDecision(Line(kind, RuntimeAuthor)) && !IsWorkerReport(Line(kind)), kind);
        foreach(var kind in new[] { "작업 보고", "작업 실패" })
            Check(IsWorkerReport(Line(kind,"다른 모델")) && !IsWorkerReport(Line(kind,"나"))
                && !IsCoordinatorDecision(Line(kind,"다른 모델")), kind);

        foreach (var kind in new[] { "직접 답변", "최종 보고", "미해결 보고" })
        {
            Check(IsCoordinatorOutcome(Line(kind)) && IsOutcome(Line(kind)) && !IsWorkerReport(Line(kind)), kind);
            Check(!IsCoordinatorOutcome(Line(kind, RuntimeAuthor)) && !IsOutcome(Line(kind, "나")), kind);
        }
        var unresolved = Line("미해결 보고", RuntimeAuthor, "  추가 정보  ");
        Check(IsRuntimeOutcome(unresolved) && !IsRuntimeOutcome(Line("미해결 보고")), "unresolved roles");
        Check(DisplayKind(Line("미해결 보고")) == "확인 필요" && DisplayKind(unresolved) == "실행 중단", "unresolved titles");
        var notice = FormatRuntimeNotice(unresolved);
        Check(notice.Title == "실행 중단" && notice.Message != notice.RawDetail && notice.RawDetail == "추가 정보", "unresolved detail");
        const string json = "유효한 JSON 결정을 반환하세요.";
        Check(FormatRuntimeNotice(unresolved with { Text = " " + json + "\n" }) == new RuntimeNotice("실행 중단",
            "지휘 모델 응답 형식을 해석하지 못해 진행이 중단되었습니다. 직전까지 반영된 변경은 유지되며, 이어서 다시 요청할 수 있습니다.", json), "JSON translation");

        foreach (var kind in new[] { "오류", "중지", "반복 한도", "복구", "권한 확인 필요" })
        {
            var readable = Line(kind, RuntimeAuthor, " 실행 상태를 확인했습니다. ");
            Check(IsRuntimeOutcome(readable) && IsRuntimeOutcome(Line(kind)) && !IsOutcome(Line(kind, "나"))
                && !IsWorkerReport(readable), kind);
            var title = kind switch { "오류" => "실행 오류", "중지" => "실행 중지", _ => kind };
            Check(FormatRuntimeNotice(readable) == new RuntimeNotice(title, readable.Text.Trim(), null), "readable " + kind);
            foreach (var raw in new[] { "System.IO.IOException: 실패", "처리 실패\n내부 상세" })
            {
                var technical = FormatRuntimeNotice(readable with { Text = raw });
                Check(technical.Title == title && technical.Message != raw && technical.RawDetail == raw, "detail " + kind);
            }
        }
        foreach (var kind in new[] { "진행 중 지시", "지시 전달 보류" })
        {
            foreach (string prompt in new[] { "구현 · 내부 지시", "구현 · 내부 지시\r\n두 번째 지시 " })
            {
                var line = Line(kind, text: prompt) with { Assignment = prompt, WorkerTitle = "구현" };
                string summary = kind == "진행 중 지시" ? "구현에 진행 중 지시를 전달했습니다." : "구현 지시 전달을 보류했습니다.";
                Check(FormatSteering(line) == new SteerDisplay(summary, prompt.Trim()), "private prompt " + kind);
                Check(FormatSteering(line with { Text = prompt + "\n사용자 보고\n다음 줄" }) ==
                    new SteerDisplay("구현 · 사용자 보고\n다음 줄", prompt.Trim()), "public report " + kind);
            }
            foreach (string raw in new[] { "worker · PRIVATE_ONLY", "worker · line1\nPRIVATE_SECOND", "PRIVATE_ONLY" })
            {
                var display = FormatSteering(Line(kind, text: raw));
                Check(display.Summary == (kind == "진행 중 지시" ? "진행 중 지시 전달" : "진행 중 지시 전달 보류") &&
                    display.WorkerPrompt == raw, "legacy private prompt " + kind);
            }
        }

        var report = Line("작업 보고");
        Check(!IsWorkerReport(Line("일반")) && DisplayKind(report) == report.Kind, "ordinary kind");
        Check(WorkerReportLabel(Line("작업 보고","검증 Astra","private report")) == "검증 Astra · 보고 보기"
            && WorkerReportLabel(Line("작업 실패","구현 · Astra") with {WorkAction="edit"}) == "구현 · Astra · 실패 보고 보기"
            && WorkerReportLabel(report with {WorkerTitle="가설 B", Model=ModelChoice.DefaultWorker}) ==
                $"가설 B · {ModelChoice.DefaultWorker.Label} · 보고 보기", "compact link for each worker");
        Check(!CanOpenInDetails(report with { Text = " ", Workers = [], Checks = [] }) &&
            CanOpenInDetails(report with { Assignment = "" }) && CanOpenInDetails(report with { Text = "내용" }) &&
            CanOpenInDetails(report with { Checks = [new("기준", "pass", "")] }) &&
            CanOpenInDetails(report with { Workers = [new() { Title = "검증", Action = "review", Task = "확인" }] }), "detail availability");
    }
}
