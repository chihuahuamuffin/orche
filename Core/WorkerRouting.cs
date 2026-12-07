using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalWorkbench.Core;

public sealed record WorkerEffortRule(string Scope, string Effort, string Quote);

internal sealed class WorkerRouting(ModelChoice worker, bool providerDefault, ModelList catalog)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    // Unambiguous imperative clauses take precedence even if the planner misses or misreads them.
    private static readonly Regex Direct = new(
        @"(?:^|(?<=[,.;!。\n]))[ \t]*(?:(?:그리고|단|대신)\s+)?(?<quote>" +
        @"(?<scope>리뷰|검증|조사|분석|구현|수정|문샷|전체|모두|review|inspect|edit|moonshot|all)(?:\s*(?:만|는|은|를|을|도))?\s*(?:은|는|=|:)?\s*" +
        @"(?<level>extra[ -]?high|xhigh|울트라|엑스트라\s*하이|미디[엄움]|하이|로우|맥스|기본값|자동|ultra|max|high|medium|low|minimal|default|auto)" +
        @"(?:(?:으?로|에서)\s*)?(?:(?:진행|설정|지정|실행|처리)?\s*(?:해\s*(?:줘|주세요)?|하세요|한다))?)(?=\s*(?:$|[,.;!。\n]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly EffortChoice[]? levels = catalog.EffortsFor(worker.Id);
    public string ModelInstructions => worker.Id != ModelList.AutoWorkerId ? "" :
        "\n모델 자동 선택: 단일 위임과 별도 검토에는 model, 병렬은 각 tasks 항목에 model을 넣으세요. 사용자 지정이 우선입니다. " +
        "단순 조회·범위가 명확한 구현은 Sol, 복잡한 설계·검증은 Astra를 우선 고려하세요. 지정 강도를 지원하는 후보에서 고르세요. 후보와 지원 강도: " +
        string.Join("; ", catalog.AutoCandidates.Select(m => m.Id + " (" + string.Join(", ",catalog.EffortsFor(m.Id)?.Select(e=>e.Id) ?? []) + ")"));
    private static readonly Regex EffortHint = new(
        @"effort|reasoning|thinking|\b(?:low|medium|high|xhigh|ultra|max|minimal|default|auto)\b|추론|강도|깊[이게]|최고|최대|최저|높[게은여]|낮[게은춰]|로우|미디[엄움]|하이|맥스|울트라|기본값|자동",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string Options => levels is {Length: > 0} ? string.Join(", ", levels.Select(l => l.Id))
        : levels == null ? "목록 확인 불가" : "default (모델에 조절 가능한 강도 없음)";

    // Only a user's own words can establish an override. Worker reports and planner proposals never enter this prompt.
    public async Task<WorkerEffortRule[]> ReadInstructions(string text, bool plannerDetectedInstruction, ICoordinator leader, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var explicitRules = new List<(int Index, WorkerEffortRule Rule)>();
        // Keep multi-line instructions, quotations, corrections and negations intact for contextual interpretation.
        if (!Regex.IsMatch(text, """[\r\n"'ꞌ`“”‘’]|예시|예를|인용|가령|라고|라면|다면|폐기|취소|이전|무시|아니|말고|하지\s*마|하지\s*말|설명|번역|요약|example|instead|ignore|discard|do not|e\.g\.""", RegexOptions.IgnoreCase))
            text = Direct.Replace(text, match =>
            {
                string scope = match.Groups["scope"].Value.ToLowerInvariant() switch
                {
                    "리뷰" or "검증" => "review", "조사" or "분석" => "inspect", "구현" or "수정" => "edit",
                    "문샷" => "moonshot", "전체" or "모두" => "all", var raw => raw
                };
                string effort = Regex.Replace(match.Groups["level"].Value.ToLowerInvariant(), @"[\s-]", "") switch
                {
                    "울트라" => "ultra", "엑스트라하이" or "extrahigh" => "xhigh", "미디엄" or "미디움" => "medium",
                    "하이" => "high", "로우" => "low", "맥스" => "max", "자동" => "auto", "기본값" => "default", var raw => raw
                };
                explicitRules.Add((match.Index,new(scope, effort, match.Groups["quote"].Value)));
                return new string(' ',match.Length);
            });
        bool needsInterpretation = !string.IsNullOrWhiteSpace(text) &&
            (EffortHint.IsMatch(text) || levels?.Any(l=>text.Contains(l.Id,StringComparison.OrdinalIgnoreCase)) == true ||
             plannerDetectedInstruction && text.Any(char.IsLetterOrDigit));
        if (!needsInterpretation) return explicitRules.Select(p=>p.Rule).ToArray();
        const string spec = """
            ORCHE_EFFORT_RULES
            아래 사용자 원문 하나에서 작업자 추론 강도를 명시적으로 지정하거나 해제한 지시만 추출하세요.
            선호를 추측하지 마세요. 예시, 인용된 보고, 질문, 지휘 모델 설정은 제외하세요. 단, 사용자 본인의 지시가 따옴표 안에 있는 경우도 문맥대로 판단하세요.
            JSON {"rules":[{"scope":"review","effort":"ultra","quote":"리뷰는 울트라로"}]} 형식입니다. 없으면 {"rules":[]}입니다.
            scope는 all(모든 워커), rest(별도 지시가 없는 나머지), inspect(조사), edit(구현), review(리뷰·검증), moonshot 또는 title:사용자가 명시한 개별 작업명입니다.
            이전 지시를 취소·정정하거나 폐기한 설정을 보여주는 경우에는 문장 전체를 읽고 최종적으로 유효한 지시만 반환하세요.
            effort는 사용자가 말한 정확한 강도 ID로 정규화하세요(로우=low, 미디엄=medium, 하이=high, 엑스트라 하이=xhigh, 울트라=ultra).
            자동 판단으로 되돌리면 auto, 공급자 기본값은 default입니다. 지원 여부를 추측해서 다른 강도로 대체하지 마세요.
            quote는 scope와 강도를 나타내는 원문의 연속된 구절을 그대로 인용하세요. 규칙을 지시 순서로 반환하세요.
            사용자 원문:
            """;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var raw = await leader.Prompt(spec + "\n" + text, [], ct);
            try
            {
                var rules = JsonSerializer.Deserialize<InstructionReply>(raw.Trim(), Json)?.Rules;
                if (rules != null && rules.All(r => r != null && !string.IsNullOrWhiteSpace(r.Quote) &&
                    text.Contains(r.Quote, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(r.Effort) &&
                    (r.Scope is "all" or "rest" or "inspect" or "edit" or "review" or "moonshot" ||
                     r.Scope?.StartsWith("title:", StringComparison.Ordinal) == true && r.Scope.Length > 6)))
                    return explicitRules.Concat(rules.Select(rule => (Index:text.IndexOf(rule.Quote,StringComparison.Ordinal), Rule:rule)))
                        .OrderBy(p=>p.Index).Select(p=>p.Rule).ToArray();
            }
            catch (JsonException) { }
        }
        throw new InvalidDataException("사용자가 지정한 워커 추론 강도를 확인하지 못했습니다. 워커 실행을 보류합니다.");
    }

    private sealed record InstructionReply(WorkerEffortRule[] Rules);

    public string? Assign(WorkerRun job, IReadOnlyList<ChatLine> inputs)
    {
        // The latest applicable direction wins; "the rest" is a fallback to more specific directions.
        WorkerEffortRule? rule = null;
        WorkerEffortRule? rest = null;
        foreach (var input in inputs)
        {
            var rules = input.EffortRules ?? [];
            rule = rules.LastOrDefault(r => r.Scope == "all" || r.Scope == job.Action ||
                job.Moonshot && r.Scope == "moonshot" || r.Scope.Equals("title:" + job.Title,StringComparison.OrdinalIgnoreCase)) ?? rule;
            rest = rules.LastOrDefault(r => r.Scope == "rest") ?? rest;
        }
        var fixedLevel = (rule ?? rest)?.Effort ?? worker.Effort?.Id ?? (providerDefault ? "default" : null);
        bool automatic = fixedLevel == null || fixedLevel == "auto";
        var id = automatic ? job.PlannedEffort : fixedLevel;
        var assigned = worker;
        if (worker.Id == ModelList.AutoWorkerId)
        {
            var candidates = catalog.AutoCandidates;
            if (candidates.Length == 0) throw new InvalidDataException("자동 선택에 사용할 Astra 또는 Sol 모델을 찾을 수 없습니다. " + catalog.Note);
            var match = candidates.FirstOrDefault(m => m.Id.Equals(job.PlannedModel,StringComparison.OrdinalIgnoreCase));
            if (match == null && candidates.Length == 1 && string.IsNullOrEmpty(job.PlannedModel)) match = candidates[0];
            if (match == null) return $"{job.Title}의 model을 후보에서 선택하세요. {ModelInstructions}";
            assigned = match;
        }
        var levels = catalog.EffortsFor(assigned.Id);
        if (levels == null && !(id == "default" && !automatic))
            throw new InvalidDataException($"{assigned.Name}의 지원 추론 강도를 확인할 수 없습니다. {catalog.Note}");
        EffortChoice? selected = null;
        bool useDefault = automatic
            ? levels is { Length: 0 } && (string.IsNullOrEmpty(id) || id == "default")
            : id == "default";
        if (!useDefault)
        {
            selected = levels?.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (selected == null)
            {
                if (automatic || worker.Id == ModelList.AutoWorkerId && catalog.AutoCandidates.Any(m => catalog.EffortsFor(m.Id)?.Any(e=>e.Id==id)==true)) return $"{job.Title}에 적용할 모델과 강도를 다시 선택하세요. {assigned.Name}의 지원 강도: {string.Join(", ",levels?.Select(e=>e.Id) ?? [])}. 지정 강도: {fixedLevel}.";
                throw new InvalidDataException($"{job.Title}에 지정한 추론 강도 '{id}'를 {assigned.Name}에서 사용할 수 없습니다. 지원 목록: {Options}.");
            }
        }
        job.AssignedModel = assigned with { Effort = selected };
        return null;
    }
}
