using LocalWorkbench.Core;
using static LocalWorkbench.Core.MessageIndexSummary;

internal static class MessageIndexCases
{
    public static void Verify()
    {
        ChatLine request = new("나", "요청", "질문");
        ChatLine extra = new("나", "추가 지시", "보충");
        ChatLine next = request with { };
        ChatLine answer = new("지휘자", "최종 보고", "최종");
        ChatLine runtime = new("실행기", "오류", "사용 권한을 확인하세요.");
        ChatLine steer = new("지휘자", "진행 중 지시", "검증 · 내부\n상태 보고");
        void Equal<T>(T actual, T expected)
        {
            if (!Equals(actual, expected)) throw new Exception($"Message index: expected {expected}, got {actual}");
        }

        ChatLine[] shared = [request, extra, answer with { Text = "처음" }, answer, runtime, next];
        Equal(Build(shared, request), new MessageIndexPreview("질문", "최종", true));
        Equal(Build(shared, extra), new MessageIndexPreview("보충", "최종", true));
        var missing = new MessageIndexPreview("질문", "아직 답변이 없습니다.", false);
        Equal(Build(shared, next), missing);
        Equal(Build(shared, request with { }, isRunning: true), missing);
        Equal(Build([request, next, answer], request, isRunning: true, livePreview: "다음 요청"), missing);

        Equal(Build([request, runtime, runtime with { Kind = "미해결 보고", Text = "유효한 JSON 결정을 반환하세요." }], request).Answer,
            "지휘 모델 응답 형식을 해석하지 못해 진행이 중단되었습니다. 직전까지 반영된 변경은 유지되며, 이어서 다시 요청할 수 있습니다.");
        Equal(Build([request, answer with { Text = "", Notification = new("**알림**", null) }], request).Answer, "알림");
        Attachment file = new("그림.png", "local", "image/png");
        Equal(Build([request, answer with { Text = "", Files = [file] }], request).Answer, "첨부 파일");
        foreach (var (files, question) in new (Attachment[], string)[] {
            ([], "메시지"), ([file], "그림.png"), ([file, file, file], "그림.png 외 2개") })
        {
            var target = request with { Text = " ", Files = files };
            Equal(Build([target], target).Question, question);
        }

        foreach (string kind in new[] { "진행 중 지시", "지시 전달 보류", "통합 결과", "기준 변경", "작업 보고" })
        foreach (string raw in new[] { "worker · PRIVATE_ONLY", "worker · line1\nPRIVATE_SECOND" })
        {
            var preview = Build([request, steer with { Kind = kind, Text = raw }], request);
            Equal(preview, missing);
            Equal(BuildAccessibleLabel(1, preview), BuildAccessibleLabel(1, missing));
        }
        Equal(Build([request, steer with { Kind = "지시 전달 보류" }], request), missing);
        MessageIndexPreview Running(string? preview, string? thought) =>
            Build([request, steer], request, isRunning: true, livePreview: preview, liveThought: thought);
        Equal(Running("**작성 중**", "생각").Answer, "작성 중");
        Equal(Running("", "**검토**").Answer, "생각 중 · 검토");
        Equal(Running(" ", null), new MessageIndexPreview("질문", "답변 생성 중...", false));

        var markdown = "# **제목**  \\*\\*강조\\*\\*  \\_기울임\\_  \\`코드\\`\n[링크](https://test)\n```cs\n본문\n```\n| --- | :---: |\n끝";
        Equal(CleanPlainText("변환 전", _ => markdown), "제목 강조 기울임 코드 링크 본문 끝");
        var converted = Build([request, answer], request, raw => $"# **{raw} 변환**");
        Equal(converted, new MessageIndexPreview("질문 변환", "최종 변환", true));
        var label = BuildAccessibleLabel(7, converted);
        Equal(label.Contains("7") && label.Contains(converted.Question) && label.Contains(converted.Answer), true);

        var longQuestion = request with { Text = new string('가', 138) + "😀끝" };
        var longAnswer = answer with { Text = new string('나', 278) + "😀끝" };
        var limited = Build([longQuestion, longAnswer], longQuestion);
        Equal(limited.Question, new string('가', 138) + "…");
        Equal(limited.Answer, new string('나', 278) + "…");
        var exact = longQuestion with { Text = longQuestion.Text[..^1] };
        Equal(Build([exact], exact).Question, exact.Text);
    }
}
