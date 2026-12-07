using System.Text.RegularExpressions;

namespace LocalWorkbench.Core;

public sealed record MessageIndexPreview(string Question, string Answer, bool HasAnswer);

public static class MessageIndexSummary
{
    public static MessageIndexPreview Build(IReadOnlyList<ChatLine> messages, ChatLine target,
        Func<string, string>? toPlainText = null, bool isRunning = false, string? livePreview = null,
        string? liveThought = null)
    {
        string Clean(string? value) => CleanPlainText(value, toPlainText);
        var question = Clean(target.Text);
        if (question.Length == 0)
        {
            question = target.Files switch
            {
                { Length: 1 } files => files[0].Name,
                { Length: > 1 } files => $"{files[0].Name} 외 {files.Length - 1}개",
                _ => "메시지"
            };
        }
        question = Limit(question, 140);
        MessageIndexPreview Result(string answer, bool hasAnswer) => new(question, Limit(answer, 280), hasAnswer);

        int index = 0;
        while (index < messages.Count && !ReferenceEquals(messages[index], target))
            index++;

        ChatLine? coordinator = null, runtime = null;
        int end = index + 1;
        for (; end < messages.Count && !messages[end].IsRequest; end++)
        {
            var line = messages[end];
            if (TranscriptPresentation.IsCoordinatorOutcome(line)) coordinator = line;
            else if (TranscriptPresentation.IsRuntimeOutcome(line)) runtime = line;
        }

        if (coordinator != null)
        {
            var answer = Clean(coordinator.Text);
            if (answer.Length == 0) answer = Clean(coordinator.Notification?.Summary);
            if (answer.Length == 0 && coordinator.Files is { Length: > 0 }) answer = "첨부 파일";
            if (answer.Length > 0) return Result(answer, true);
        }
        if (runtime != null)
            return Result(TranscriptPresentation.FormatRuntimeNotice(runtime).Message, true);
        if (isRunning && end == messages.Count)
        {
            var preview = Clean(livePreview);
            if (preview.Length > 0) return Result(preview, false);
            var thought = Clean(liveThought);
            return Result(thought.Length > 0 ? "생각 중 · " + thought : "답변 생성 중...", false);
        }
        return Result("아직 답변이 없습니다.", false);
    }

    public static string BuildAccessibleLabel(int oneBasedNumber, MessageIndexPreview preview) =>
        $"{oneBasedNumber}번 질문: {preview.Question}. 답변: {preview.Answer}";

    public static string CleanPlainText(string? raw, Func<string, string>? toPlainText = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var text = (toPlainText?.Invoke(raw) ?? raw).ReplaceLineEndings("\n");
        text = Regex.Replace(text, @"\\([*_`])", "$1");
        text = Regex.Replace(text, @"(?m)^[ \t]*(?:`{3,}|~{3,})[^\n]*$", "");
        text = Regex.Replace(text, @"(?m)^[ \t]*\|?[ \t]*:?-{3,}:?[ \t]*(?:\|[ \t]*:?-{3,}:?[ \t]*)*\|?[ \t]*$", "");
        text = Regex.Replace(text, @"(?m)^[ \t]*#{1,6}(?=[ \t]|$)", "");
        text = Regex.Replace(text, @"!?\[([^\]\n]*)\]\([^) \n]+\)", "$1");
        text = text.Replace("**", "").Replace("__", "").Replace("`", "");
        text = Regex.Replace(text, @"(?<!\w)([*_])(?=\S)(.+?)\1(?!\w)", "$2");
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static string Limit(string value, int maximum)
    {
        if (value.Length <= maximum) return value;
        int end = maximum - 1;
        if (char.IsHighSurrogate(value[end - 1]) && char.IsLowSurrogate(value[end])) end--;
        return value[..end] + "…";
    }
}
