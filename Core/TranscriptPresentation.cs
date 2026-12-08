using System.Text.RegularExpressions;

namespace LocalWorkbench.Core;

public sealed record RuntimeNotice(string Title, string Message, string? RawDetail);
public sealed record SteerDisplay(string Summary, string? WorkerPrompt);

public record QuotaRowDetail(QuotaDetail Source, DateTimeOffset CreatedAt) : System.ComponentModel.INotifyPropertyChanged
{
    public string Detail { get; private set; } = Source.Format(CreatedAt);
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public string RefreshDetail(DateTimeOffset now)
    {
        string current = Source.Format(now);
        if (Detail != current)
        {
            Detail = current;
            PropertyChanged?.Invoke(this, new(nameof(Detail)));
        }
        return Detail;
    }

    public virtual bool Equals(QuotaRowDetail? other) =>
        other != null && EqualityContract == other.EqualityContract && Source == other.Source && Detail == other.Detail;
    public override int GetHashCode() => HashCode.Combine(EqualityContract, Source);
}

public static class TranscriptPresentation
{
    public const string RuntimeAuthor = "실행기";

    public static bool IsRuntime(ChatLine line) => line.Author == RuntimeAuthor;
    public static bool IsUser(ChatLine line) => line.Author == "나";
    public static bool IsCoordinatorOutcome(ChatLine line) =>
        !IsUser(line) && !IsRuntime(line) && line.Kind is "직접 답변" or "최종 보고" or "미해결 보고";

    public static bool IsRuntimeOutcome(ChatLine line) =>
        (IsRuntime(line) && line.Kind is ("미해결 보고" or "크레딧 소진")) ||
        (!IsUser(line) && line.Kind is "오류" or "중지" or "반복 한도" or "복구" or "권한 확인 필요");

    public static bool IsOutcome(ChatLine line) => IsCoordinatorOutcome(line) || IsRuntimeOutcome(line);

    public static bool IsWorkerReport(ChatLine line) =>
        !IsUser(line) && !IsRuntime(line) && line.Kind is "작업 보고" or "작업 실패";

    public static bool IsCoordinatorDecision(ChatLine line) =>
        !IsUser(line) && !IsRuntime(line) &&
        (line.Kind.StartsWith("위임", StringComparison.Ordinal) ||
         line.Kind is "진행 중 지시" or "지시 전달 보류" or "기준 변경" or "수정안 결정" or "수정안 대체");

    public static string WorkerReportLabel(ChatLine line)
    {
        string role = line.WorkerTitle ?? line.WorkAction switch
        {
            "inspect" => "조사", "edit" => "구현", "review" => "검증", _ => ""
        };
        string model = line.Model?.Label ?? line.Author;
        string source = role.Length == 0 || model.StartsWith(role, StringComparison.Ordinal) ? model : role + " · " + model;
        return source + (line.Kind == "작업 실패" ? " · 실패 보고 보기" : " · 보고 보기");
    }

    public static string DisplayKind(ChatLine line) => (IsRuntime(line), line.Kind) switch
    {
        (false, "미해결 보고") when IsCoordinatorOutcome(line) => "확인 필요",
        (true, "미해결 보고") => "실행 중단",
        (true, "오류") => "실행 오류",
        (true, "중지") => "실행 중지",
        _ => line.Kind
    };

    public static RuntimeNotice FormatRuntimeNotice(ChatLine line)
    {
        var raw = line.Text.Trim();
        if (Regex.IsMatch(raw, @"JSON\s*(?:결정|응답)\s*(?:형식)?[을를]?\s*(?:반환|출력)", RegexOptions.IgnoreCase))
            return new("실행 중단", "지휘 모델 응답 형식을 해석하지 못해 진행이 중단되었습니다. 직전까지 반영된 변경은 유지되며, 이어서 다시 요청할 수 있습니다.", raw);

        var title = DisplayKind(line);
        const string unresolved="미해결 검증 기준: ";
        if(line.Kind=="미해결 보고" && raw.StartsWith(unresolved,StringComparison.Ordinal))
            return new("검증 확인 필요","완료 처리에 필요한 검증이 남아 있습니다.\n"+raw[unresolved.Length..],raw);
        if(line.Kind=="오류" && raw.Contains("Antigravity session/prompt:",StringComparison.Ordinal) &&
            Regex.IsMatch(raw,@"(?i)quota[_ -]*(?:exceeded|exhausted)|exhausted.{0,40}quota|usage limit reached"))
            return new("지휘 모델 사용 한도","Antigravity가 지휘 모델의 사용 한도 도달을 보고했습니다. 한도가 초기화되면 재개하거나 지휘 모델을 변경하세요.",raw);

        if (line.Kind == "미해결 보고")
            return new(title, "요청을 마무리하기 전에 실행이 중단되었습니다. 상세 내용을 확인하고 이어서 요청할 수 있습니다.", raw);

        if (raw.Length > 0 && !raw.Contains('\n') && !raw.Contains('\r') && Regex.IsMatch(raw, "[가-힣]") &&
            !Regex.IsMatch(raw, @"Exception\b|0x[\da-fA-F]+|\bHRESULT\b|[A-Za-z]:\\"))
            return new(title, raw, null);

        var summary = line.Kind switch
        {
            "중지" => "실행이 중지되었습니다.",
            "반복 한도" => "요청 처리 중 반복 한도에 도달했습니다.",
            "복구" => "실행 복구에 관한 안내가 있습니다.",
            "권한 확인 필요" => "작업을 계속하려면 접근 권한을 확인해 주세요.",
            _ => "요청을 처리하는 중 오류가 발생했습니다."
        };
        return new(title, summary, raw.Length == 0 ? null : raw);
    }

    public static SteerDisplay FormatSteering(ChatLine line)
    {
        if (line.Assignment is {} assignment)
        {
            var target = line.WorkerTitle ?? "작업자";
            var suffix = line.Text.StartsWith(assignment, StringComparison.Ordinal) ? line.Text[assignment.Length..] : "";
            var report = suffix.StartsWith('\r') || suffix.StartsWith('\n') ? suffix.Trim() : "";
            var summary = report.Length > 0 ? $"{target} · {report}" : line.Kind == "진행 중 지시"
                ? $"{target}에 진행 중 지시를 전달했습니다." : $"{target} 지시 전달을 보류했습니다.";
            return new(summary, assignment.Trim());
        }
        var summaryOnly = line.Kind == "지시 전달 보류" ? "진행 중 지시 전달 보류" : "진행 중 지시 전달";
        return new(summaryOnly, line.Text);
    }

    public static bool CanOpenInDetails(ChatLine line) =>
        line.Assignment is not null || !string.IsNullOrWhiteSpace(line.Text) ||
        line.Workers is { Length: > 0 } || line.Checks is { Length: > 0 };
}
