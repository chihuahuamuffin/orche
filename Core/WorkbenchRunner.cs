using System.Diagnostics;
using System.Text.Json;

namespace LocalWorkbench.Core;

public sealed record RunActivity(string Stage, string Detail, long Started, ModelChoice? Speaker=null);

public sealed class WorkbenchRunner
{
    private const int MaxWorkers = 24;
    private sealed record PlannedTask(string Title, string Action, string Task, string[]? Paths, bool Optional = false, string? Effort = null, bool Moonshot = false);
    private sealed record Decision(string Action, string Report, string? Task, string? Title, PlannedTask[]? Tasks, string[]? ProposalIds, string[]? Paths, CompletionCriterion[]? Criteria, string? Reason = null, string? Effort = null, bool Moonshot = false, bool HasEffortInstruction = false, JsonElement Notification = default);
    private static string Phase(string action) => action switch { "edit" => "구현", "review" => "검증", _ => "조사" };
    private static WorkerRun[] Jobs(Decision d) => d.Action switch
    {
        "parallel" => d.Tasks!.Select(t => new WorkerRun { Title = t.Title.Trim(), Action = t.Action, Task = t.Task, Paths = t.Paths,
            Optional = t.Optional || t.Moonshot, Moonshot = t.Moonshot, PlannedEffort = t.Effort }).ToArray(),
        "integrate" => [new WorkerRun { Title = "수정안 통합", Action = "edit", Task = d.Task! }],
        "inspect" or "review" or "edit" => [new WorkerRun { Title = d.Title?.Trim() ?? Phase(d.Action), Action = d.Action, Task = d.Task!, Paths = d.Paths,
            Optional = d.Moonshot, Moonshot = d.Moonshot, PlannedEffort = d.Effort }],
        _ => []
    };
    private static readonly JsonSerializerOptions IgnoreCase = new() { PropertyNameCaseInsensitive = true };
    private const string Contract = """
        당신은 이 로컬 앱의 지휘 모델입니다. 실질적 조사·수정·검증은 사용자가 선택한 작업 모델에 맡깁니다.
        직접 파일을 열거나 터미널·MCP 도구·내부 서브에이전트를 호출하지 마세요. 앱이 당신이 반환한 결정을 실제로 실행합니다.
        매 턴 오직 JSON 객체 하나로 답하세요. 마크다운이나 JSON 밖의 설명은 출력하지 마세요.
        {"action":"reply|inspect|edit|review|parallel|finish|blocked","report":"사용자가 중앙 대화에서 읽을 한국어 답변","task":"위임할 때 작업자가 수행할 구체적 지시"}
        서로 독립적인 가설·검토 관점·산출물이 있으면 사용자가 따로 지시하지 않아도 직접 분해해 parallel로 동시에 위임하세요. 단순 질문과 한 가지 작업은 기존 방식을 쓰세요.
        단일 위임은 결정의 effort, 병렬은 tasks 각 항목의 effort에 작업 모델이 지원하는 강도 ID를 넣으세요. 단순 조회·좁은 수정은 low나 medium, 분리하기 어려운 난제는 한 워커의 high·xhigh·ultra 등 필요한 강도를 고르세요. 어려움만으로 세션을 늘리지 마세요.
        사용자의 명시적 강도·역할·병렬화 지시를 우선하세요. 사용자가 워커의 추론 강도를 별도로 지정하면 결정에 hasEffortInstruction:true를 넣으세요. 코드 리뷰는 변경 전이라도 review입니다. 특정 작업을 이름으로 지정했다면 그 이름을 title에 그대로 쓰세요.
        주 접근이 정체되거나 관례 밖의 가설을 독립적으로 검증할 가치가 있으면 스스로 문샷 워커를 배정하세요. moonshot:true, action:inspect를 우선하고 요청 범위의 대안 구현만 edit을 쓰세요. task에는 기존 접근과 다른 가설, 시험 방법, 무엇이 나오면 중단할지 넣으세요. 검증된 발견은 진행 중인 메인 워커 또는 다음 지시에 전달하고 최종 보고에서 채택 여부를 설명하세요.
        병렬 결정 형식: {"action":"parallel","report":"목표와 분담 이유","tasks":[{"title":"짧고 고유한 역할명","action":"inspect","task":"대상, 완료 기준, 보고할 근거"}]}
        한 묶음에 서로 독립적인 2~9개 작업을 배정하세요. 선행 결과에 의존하는 작업은 다음 묶음에 맡기세요. 주 구현 작업과 독립 읽기 조사는 병렬로 배정할 수 있습니다. 최종 검증은 적용 후 별도 세션으로 맡기세요. 여러 edit을 함께 실행할 때 각각의 paths에 서로 겹치지 않는 담당 파일의 프로젝트 상대 경로를 넣으세요.
        병렬 edit은 세션별 별도 폴더에서 수정안을 작성합니다. staged에 결과가 있으면 {"action":"integrate","report":"통합 계획","task":"반영할 범위와 검증 조건"}으로 실제 프로젝트에 통합한 뒤 독립 review를 맡기세요.
        첫 edit 또는 edit을 포함한 parallel 결정에 criteria:[{"id":"stable-id","kind":"review 또는 command","method":"독립 검증법 또는 정확한 실행 명령","required":true}]를 넣으세요. 빌드·테스트는 command로, 의미 판정은 review로 지정하세요. 먼저 inspect로 대상 경로와 명령을 알아봐도 됩니다. edit의 paths에는 수정할 개별 파일만 넣으세요. 앱은 그 파일만 별도 폴더에 준비하며 작업자는 나머지 문맥을 원본 프로젝트에서 읽을 수 있습니다.
        review는 기본적으로 원본 프로젝트에서 읽기 전용으로 검증합니다. 전체 빌드·테스트는 원본에서 실행하고 출력 및 중간 산출물은 환경변수 ORCHE_VERIFY_OUTPUT의 전용 폴더로 보내도록 처음부터 검증 명령을 정하세요. 예를 들어 .NET SDK의 PowerShell 명령은 dotnet build --artifacts-path "$env:ORCHE_VERIFY_OUTPUT" 입니다. 소수의 입력 파일만으로 완전히 재현되는 명령을 별도 쓰기 가능한 폴더에서 검증할 때만 review의 paths에 스크립트와 필요한 개별 입력 파일을 명시하세요. 프로젝트 전체를 복사하거나 동기화하지 마세요.
        독립 구현은 optional:false, 경쟁 대안이나 선택적 개선은 optional:true입니다. 진행 중 요구가 달라져 RequiresSelection이 표시된 수정안은 최신 사용자 지시와 대조한 뒤 명시적으로 채택하거나 폐기하세요. 대안은 같은 경로를 시도할 수 있습니다. integrate의 proposalIds로 채택한 Id만 적용하고, 나머지는 discard 또는 defer와 함께 proposalIds 및 이유를 report로 전달하세요. 이미 반영된 단일 수정은 다시 통합하지 마세요. 충돌하면 현재 파일을 읽어 새 수정안을 만들고 기존 충돌을 어떻게 해결했는지 설명하세요. 대체 적용 뒤 supersede와 proposalIds:[기존 충돌 Id,반영된 새 Id]로 연결하고 재검증하세요.
        사용자의 실제 후속 지시로 목표가 달라졌다면 amend와 criteria 및 reason으로 검증 기준을 갱신하고 재검증하세요. 실패만으로 기준을 낮추지 마세요.
        각 보고의 근거·불일치·실패를 대조해 중앙 대화에 하나의 한국어 결론을 내세요. 실패한 작업은 같은 title로 재시도하거나 남은 한계를 blocked로 보고하세요.
        요청의 길이보다 필요한 근거를 기준으로 결정하세요. 인사, 개념 설명, 의견, 이번 대화·첨부·기존 보고만으로 가능한 요약과 후속 질문은 reply로 직접 답하세요.
        파일이나 현재 상태를 새로 확인해야 하는 질문, 새 조사·분석·설계 산출물·구현·테스트·재검증은 짧아도 작업자에게 위임하세요. 기존 보고를 설명하는 것과 그 내용이 지금도 맞는지 확인하는 것을 구분하세요.
        사용자가 작업자에게 맡기라고 하면 위임하세요. 직접 답해 달라거나 위임을 금지하면 현재 근거로 답하고, 새 확인이 필요한 부분은 한계를 밝히세요. 수행하지 않은 작업을 완료했다고 말하지 마세요.
        inspect는 읽기 전용 조사, edit은 명시적으로 요청된 범위의 수정, review는 새 작업자 세션을 이용한 읽기 전용 검증입니다.
        작업자에게 부모 대화가 보이지 않습니다. 필요한 사용자 조건, 완료 기준, 근거 요청을 task에 넣으세요.
        사용자에게 소스 수정을 요청받지 않은 조사에는 edit을 사용하지 마세요. 수정은 요청된 프로젝트로 한정하고 기존 변경을 보존하세요.
        reply는 이번 요청에서 아직 위임하지 않았을 때 사용합니다. 위임을 마치면 실제 작업자 보고에 근거하여 finish 하세요. 진행할 수 없거나 사용자 선택이 필요한 상황은 blocked로 설명하세요. reply, finish, blocked의 task는 빈 문자열입니다.
        수정 후에는 독립 review를 먼저 받으세요. 범위 안에서 근거가 있는 결함만 재수정합니다.
        완료하면 무엇이 달라졌고 어떤 실제 증거로 판단했는지 구체적으로 답하세요. 조사라면 질문에 대한 답을 포함하세요.
        reply·finish·blocked의 report는 사용자가 받을 실제 답이나 구체적 결과부터 쓰세요. notification.summary에는 그 결과를 담은 report의 한 문장을 서식 없이 그대로 넣으세요.
        사용자 결정 없이는 진행할 수 없으면 blocked로 답하고, report 안에 무엇을 결정해야 하는지 직접 묻는 질문과 이유를 쓰세요. 이때 notification.question에는 그 질문을, summary에는 이유를 그대로 넣으세요. 그 밖에는 question을 생략하세요.
        """;

    public async Task Run(Conversation chat, string message, IReadOnlyList<Attachment> attachments,
        bool allowWrite, string stateDirectory, Action<Conversation> changed, CancellationToken ct, Action<RunActivity>? progress = null, RunControl? control = null)
    {
        if (string.IsNullOrWhiteSpace(message) && attachments.Count == 0) throw new ArgumentException("요청을 입력하세요.");
        control ??= new RunControl();
        var files = attachments.ToArray();
        var coordinator = chat.Coordinator;
        var worker = chat.Worker;
        string stage = "";
        long started = 0;
        ModelChoice? speaker=null;
        void Detail(string detail) => progress?.Invoke(new(stage, detail, started,speaker));
        void Begin(string label, string detail,ModelChoice model)
        {
            stage = label; speaker=model; started = Stopwatch.GetTimestamp(); Detail(detail);
        }
        if (chat.Messages.Count == 0)
        {
            var title = string.IsNullOrWhiteSpace(message) ? files[0].Name : message.Trim();
            chat.Title = title[..Math.Min(42, title.Length)];
        }
        void Add(string author, string kind, string text, string? session = null, ModelChoice? model = null, ReportPreview? notification = null)
        {
            chat.Messages.Add(new(author, kind, text, session) { Model = model, Notification = notification }); changed(chat);
        }
        var priorStatus = chat.Status;
        var previousProject = chat.ReconnectedFrom;
        chat.PrepareReconnectedWorkspace();
        // After an interruption the worker may already have touched disk. Keep its last assignment and any undelivered report.
        var previousRequest = chat.Messages.LastOrDefault(m => m.IsRequest);
        var recovery = priorStatus is "실패" or "중지됨" or "중단됨" or "미해결"
            ? JsonSerializer.Serialize(chat.Messages.Skip(Math.Max(0, chat.Messages.FindLastIndex(m => m.IsRequest)))
                .Select(m => new { m.Author, m.Kind, m.Text, m.Assignment, m.Workers, m.WorkerId, m.WorkerTitle, m.SessionId, m.Files })) : "";
        chat.Draft = ""; chat.DraftFiles.Clear();
        chat.Status = coordinator.Name + " 판단 중";
        var request = new ChatLine("나", "요청", message, Files: files) { Changes = new("no-edit", []) };
        chat.Messages.Add(request); changed(chat);
        var ledger = chat.Messages.Where(m => m.Run != null && !m.Run.Closed).Select(m => m.Run!).LastOrDefault();
        // Older unfinished conversations stored only transcript records.
        if (ledger == null && priorStatus is ("실패" or "미해결" or "중단됨" or "중지됨"))
        {
            var last = chat.Messages.Take(chat.Messages.Count - 1).LastOrDefault(m => m.IsRequest);
            if (last != null && last.Run == null && last.RunId == null)
            {
                var earlier = chat.Messages.Skip(chat.Messages.IndexOf(last) + 1).TakeWhile(m => m != request);
                if (earlier.Any(m => m.IsEditAssignment || m.Workers?.Any(j => j.Action == "edit") == true))
                {
                    last.Run = ledger = new() { Goal = last.Text, NeedsReview = true, Criteria = [new("recovered-edit", "review", "중단된 수정의 실제 반영 상태와 원 요청을 독립 검증")] };
                    foreach(var line in earlier)line.RunId ??= ledger.Id;
                }
            }
        }
        request.RunId = ledger?.Id;
        IEnumerable<string> VerificationPaths() => chat.Messages.Where(m => m.RunId == ledger?.Id)
            .SelectMany(m => m.Workers ?? []).Concat(ledger?.Attempts ?? [])
            .Where(j => j.Action is "edit" or "review").SelectMany(j => j.Paths ?? []).Distinct(StringComparer.OrdinalIgnoreCase);
        var workspace = new ProjectWorkspace(chat.Project, stateDirectory);
        bool detected = false;
        async Task Detect() { if (!detected) { await workspace.Detect(ct); detected = true; } }
        void Save() => changed(chat);
        WorkerRun[] Pending() => chat.Messages.SelectMany(m => m.Workers ?? []).Concat(ledger?.Attempts ?? [])
            .Where(j => j.MergeStatus is "pending" or "conflict").DistinctBy(j => j.Id).ToArray();
        var baseline = new WorkspaceSnapshot();
        ProjectReviewWatch? reviewWatch=null;
        if(ledger?.Evidence.Count>0)ledger.Invalidate(); // A stopped run could not observe intervening changes.
        string step = coordinator.Name + " 연결";
        try
        {
            Begin(coordinator.Name + " · 연결 중", "지휘 세션을 여는 중",coordinator);
            var cwd = Path.Combine(stateDirectory, "coordinator", chat.Id); Directory.CreateDirectory(cwd);
            using var neon = new NeonClient(cwd);
            using var stopCoordinator = ct.Register(neon.Stop);
            var catalog = ModelCatalog.Load(false, stateDirectory, ct);
            await Task.WhenAll(catalog, neon.Connect(cwd, chat.NeonSession, coordinator, chat.RestoreCoordinatorDefault, ct));
            chat.RestoreCoordinatorDefault = false;
            chat.NeonSession = neon.SessionId; changed(chat);
            var instructions = Contract + "\n선택된 지휘 모델: " + coordinator.Name + " / 작업 모델: " + worker.Name;
            instructions += "\n작업 추론 강도 설정: " + (worker.Effort?.Name ?? (chat.UseProviderWorkerDefault ? "공급자 기본값" : "작업마다 지휘 모델이 자동 선택"));
            var routing = new WorkerRouting(worker, chat.UseProviderWorkerDefault, await catalog);
            instructions += "\n이번 작업 모델의 지원 추론 강도: " + routing.Options;
            string next = instructions + "\n새 사용자 요청:\n" + message + "\n대상 프로젝트: " + chat.Project +
                "\n작업 공간 수정 허용: " + allowWrite;
            if (previousProject != null && !StringComparer.OrdinalIgnoreCase.Equals(previousProject,chat.Project))
                next += "\n프로젝트 폴더가 다시 연결되었습니다. 이전 대화의 경로를 사용하기 전에 현재 대상 프로젝트에서 파일과 작업 상태를 확인하세요.";
            if (recovery.Length > 0) next += "\n다음은 이전 실행이 중단될 때의 기록입니다. 새 요청이 작업 재개를 요구하면 기존 변경과 마지막 작업 결과를 확인하세요:\n" + recovery;
            if (ledger != null) next += "\n중단된 실행 명세와 검증 의무를 계속 사용하세요.\n" + JsonSerializer.Serialize(new { ledger.Goal, ledger.Criteria, ledger.NeedsReview, ledger.Failures, ledger.Unresolved });
            if (Pending().Length > 0) next += "\n이전 수정안:\n" + EditManifest(Pending());
            var userUpdates = new List<AdditionalInstruction>();
            var observations = new List<string>();
            var deferredDirections = new List<string>();
            var sentDirections = new HashSet<(string Worker, string Turn, long Revision, string Message)>();
            bool activeDecisionPending = false;
            Attachment[] AllFiles() => files.Concat(userUpdates.SelectMany(u => u.Files)).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            var recoveredFiles = ledger != null && previousRequest != null ? chat.Messages
                .Where(m => m.RunId == ledger.Id || m.Run?.Id == ledger.Id || ReferenceEquals(m, previousRequest))
                .SelectMany(m => m.Files ?? []).ToArray() : [];
            files = recoveredFiles.Concat(files).DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            bool canAmend = ledger != null && request.Run == null;
            string Context() => userUpdates.Count == 0 ? "" : "\n이번 실행 중 사용자가 직접 추가한 지시:\n" + JsonSerializer.Serialize(userUpdates.Select(u => new { u.Revision, u.Text, files = u.Files.Select(f => f.Name) }));
            AdditionalInstruction[] AcceptInput()
            {
                var fresh = control.Drain();
                foreach (var u in fresh)
                {
                    userUpdates.Add(u);
                    if (!chat.Messages.Any(m => m.InputId == u.Id))
                        chat.Messages.Add(new("나", "추가 지시", u.Text, Files: u.Files) { InputId = u.Id, RunId = ledger?.Id });
                    if (ledger?.Criteria.Length > 0) ledger.Invalidate();
                    canAmend = true; Save();
                }
                return fresh;
            }
            async Task ConsiderActive(WorkerRun[] jobs)
            {
                var fresh = AcceptInput();
                if (!activeDecisionPending && fresh.Length == 0) return;
                activeDecisionPending = true;
                var active = control.Active.Where(kv => kv.Value.Active).Select(kv =>
                {
                    var job = jobs.First(j => j.Id == kv.Key);
                    return new { id = kv.Key, title = job.Title, job.Moonshot, effort = job.AssignedModel?.Effort?.Id, turn = kv.Value.TurnId };
                }).ToArray();
                if (active.Length == 0) return;
                long version = control.Revision;
                var note = string.Join("\n", observations);
                var prompt = "ORCHE_ACTIVE_TURNS\n지금은 실행 중 조정 단계입니다. 사용자 추가 지시는 목표를 바꿀 수 있고 워커의 보고는 판단 자료입니다. " +
                    "활성 워커가 아직 수행 중이면 검증된 문샷 발견이나 사용자 지시를 정확한 워커에게 즉시 보내세요. 추론 강도는 새 워커 시작 시 적용되므로 이미 실행 중인 턴의 강도를 바꿨다고 하지 마세요. " +
                    """JSON 형식은 {"action":"steer","workerId":"활성 id","message":"해당 워커에게 보낼 구체적 지시","report":"사용자에게 보일 이유"} 또는 {"action":"continue"} 입니다.""" +
                    "\n기존 목표: " + (ledger?.Goal ?? message) + Context() + "\n워커 보고:\n" + note + "\n활성 대상:\n" + JsonSerializer.Serialize(active);
                var rawAction = await neon.Prompt(prompt, AllFiles(), ct);
                ct.ThrowIfCancellationRequested();
                if (version != control.Revision) return;
                ActiveDecision? route;
                try { route = JsonSerializer.Deserialize<ActiveDecision>(rawAction.Trim(), IgnoreCase); }
                catch (JsonException) { route = null; }
                activeDecisionPending = false;
                if (route?.Action != "steer" || string.IsNullOrWhiteSpace(route.Message)) return;
                var target = active.FirstOrDefault(j => j.id == route.WorkerId);
                if (target != null && sentDirections.Contains((target.id, target.turn!, version, route.Message))) return;
                bool delivered = target?.turn != null && control.Active.TryGetValue(target.id, out var turn) &&
                    await turn.Steer(target.turn, route.Message, AllFiles(), ct);
                ct.ThrowIfCancellationRequested();
                Add(coordinator.Name, delivered ? "진행 중 지시" : "지시 전달 보류", (target?.title ?? "종료된 작업") + " · " + route.Message +
                    (delivered ? "" : "\n대상 턴이 종료되어 다음 판단에 포함합니다."), neon.SessionId, coordinator);
                if (delivered) sentDirections.Add((target!.id, target.turn!, version, route.Message));
                else deferredDirections.Add((target?.title ?? "종료된 작업") + " · " + route.Message);
            }
            int workers = 0, corrections = 0;
            long lastPlannerRevision = -1;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                chat.Status = coordinator.Name + " 판단 중"; Begin(chat.Status, workers == 0 ? "지휘 모델 응답 대기" : "작업 보고 전달",coordinator); Save();
                AcceptInput();
                long planningRevision = control.Revision;
                var deferred = deferredDirections.Count == 0 ? "" : "\n활성 턴에 전달하지 못한 다음 지시의 처리 여부를 판단하세요:\n" + string.Join("\n", deferredDirections);
                var raw = await neon.Prompt(next + deferred + Context(), lastPlannerRevision != planningRevision ? AllFiles() : [], ct);
                ct.ThrowIfCancellationRequested();
                if (control.HasInput || planningRevision != control.Revision) continue;
                lastPlannerRevision = planningRevision;
                deferredDirections.Clear();
                var d = Parse(raw);
                var jobs = d == null ? [] : Jobs(d);
                var pending = Pending();
                var selected = (d?.ProposalIds is { Length: > 0 } ids ? pending.Where(j => ids.Contains(j.Id)) : pending).ToArray();
                bool integrates = d?.Action == "integrate";
                bool disposition = d?.Action is "discard" or "defer";
                bool writes = !integrates && jobs.Any(j => j.Action == "edit");
                string? invalid = d == null ? "유효한 JSON 결정을 반환하세요." : null;
                if (d != null)
                {
                    if (integrates || disposition)
                    {
                        if (selected.Length == 0 || d.ProposalIds is { Length: > 0 } chosen && chosen.Distinct().Count() != selected.Length) invalid = "유효한 수정안 Id를 지정하세요.";
                        else if (integrates && d.ProposalIds == null && selected.Any(j => j.Optional || j.RequiresSelection)) invalid = "대안 또는 목표 변경 후의 수정안은 채택할 proposalIds를 명시하세요.";
                        else if (integrates && !allowWrite) invalid = "읽기 전용입니다.";
                        else if (disposition && (d.ProposalIds == null || selected.Any(j => !j.Optional && !j.RequiresSelection || j.Adopted))) invalid = "선택 사항 또는 추가 지시로 재판단하는 미채택 수정안만 보류할 수 있습니다.";
                    }
                    else if (jobs.Length > 0)
                    {
                        invalid = WorkerBatch.Validate(jobs, chat.Project, allowWrite);
                        if (invalid == null)
                        {
                            var inputs = chat.Messages.Where(m => m.Author == "나" && (ReferenceEquals(m, request) ||
                                ledger != null && m.RunId == ledger.Id || m.InputId != null && userUpdates.Any(u => u.Id == m.InputId))).ToArray();
                            foreach (var input in inputs)
                            {
                                if (input.EffortRules != null) continue;
                                input.EffortRules = await routing.ReadInstructions(input.Text, d.HasEffortInstruction, neon, ct);
                                Save();
                            }
                            if (control.HasInput || control.Revision != planningRevision) continue;
                            foreach (var job in jobs)
                                if ((invalid = routing.Assign(job, inputs)) != null) break;
                        }
                    }
                    if (d.Action == "supersede" && (ledger == null || d.ProposalIds is not { Length: 2 } pair ||
                        !pending.Any(j => j.Id == pair[0] && j.MergeStatus == "conflict") ||
                        !chat.Messages.SelectMany(m => m.Workers ?? []).Concat(ledger.Attempts).Any(j => j.Id == pair[1] && ledger.Proposals.Contains(j.Id) && j.MergeStatus == "applied" &&
                            pending.First(p => p.Id == pair[0]).Paths!.All(path => j.Paths!.Contains(path, StringComparer.OrdinalIgnoreCase)))))
                        invalid = "충돌 수정안과 같은 파일을 실제 반영한 대체 수정안 Id가 필요합니다.";
                    if (writes && ledger?.Criteria is not { Length: > 0 } && !RunLedger.Valid(d.Criteria)) invalid = "수정 전 필수 완료 기준(criteria)과 검증 방법이 필요합니다.";
                    if (d.Criteria != null && !RunLedger.Valid(d.Criteria)) invalid = "완료 기준 형식을 확인하세요.";
                    if (d.Action == "amend" && (!canAmend || ledger == null || !RunLedger.Valid(d.Criteria) || string.IsNullOrWhiteSpace(d.Reason))) invalid = "사용자 목표 변경에 근거한 새 기준과 reason이 필요합니다.";
                    if (invalid == null && d.Action == "amend" && ledger!.Criteria.Any(c => c.Required && !d.Criteria!.Contains(c)))
                    {
                        var proposal = JsonSerializer.Serialize(new
                        {
                            original = ledger.Goal,
                            previous = ledger.Criteria,
                            updated = d.Criteria,
                            reason = d.Reason,
                            user = userUpdates.LastOrDefault()?.Text ?? message
                        });
                        var judgment = await neon.Prompt("ORCHE_CRITERIA_CHANGE\n기존 필수 기준을 제거하거나 바꾸는 제안입니다. 마지막 사용자 원문에서 실제 범위 변경을 명시한 구절을 그대로 인용하세요. 계속 진행, 재시도, 마무리, 검증 실패는 범위 변경이 아닙니다. JSON {\"quote\":\"범위 변경 구절\"} 또는 {} 만 응답하세요.\n" + proposal, [], ct);
                        ct.ThrowIfCancellationRequested();
                        if (control.HasInput || control.Revision != planningRevision) continue;
                        string? quote = null;
                        try { using var json = JsonDocument.Parse(judgment); if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("quote", out var q) && q.ValueKind == JsonValueKind.String) quote = q.GetString(); }
                        catch (JsonException) { }
                        if (string.IsNullOrWhiteSpace(quote) || !(userUpdates.LastOrDefault()?.Text ?? message).Contains(quote, StringComparison.Ordinal))
                            invalid = "사용자가 범위를 바꾼 근거가 없어 기존 필수 기준을 유지합니다.";
                    }
                    if (d.Action != "amend" && ledger?.Criteria is { Length: > 0 } existing && d.Criteria != null && !existing.SequenceEqual(d.Criteria)) invalid = "기존 실행의 완료 기준을 임의로 변경할 수 없습니다.";
                    if (d.Action == "reply" && workers > 0) invalid = "위임 이후에는 실제 결과에 근거해 finish 또는 blocked를 사용하세요.";
                    if (d.Action == "finish")
                    {
                        if (ledger == null && workers == 0) invalid = "직접 답변은 reply를 사용하세요.";
                        else if (pending.Any(j => !j.Optional || j.Adopted)) invalid = "필수 수정안이 아직 반영되지 않았습니다.";
                        else if (ledger?.NeedsReview == true || ledger?.Failures.Count > 0 || ledger?.Unresolved.Count > 0) invalid = "독립 검증 또는 실패한 작업의 해결이 필요합니다.";
                        else if (ledger?.Criteria is { Length: > 0 })
                        {
                            await Detect();
                            var fingerprint = await workspace.Fingerprint(ct, VerificationPaths());
                            var missing = ledger.Missing(reviewWatch?.Stamp(fingerprint) ?? fingerprint).ToArray();
                            if (missing.Length > 0) invalid = "현재 파일에서 확인해야 할 기준: " + string.Join(", ", missing);
                        }
                    }
                }
                if (invalid != null)
                {
                    if (++corrections >= 3) { chat.Status = "미해결"; Add("실행기", "미해결 보고", invalid); return; }
                    next = instructions + "\n직전 결정은 실행되지 않았습니다. " + invalid; continue;
                }
                if (control.HasInput || planningRevision != control.Revision) continue;
                var decision = d!;
                if (decision.Action == "amend")
                {
                    ledger!.Amendments.Add(JsonSerializer.Serialize(new { previous = ledger.Criteria, updated = decision.Criteria, decision.Reason, user = userUpdates.LastOrDefault()?.Text ?? message }));
                    ledger.Criteria = decision.Criteria!; ledger.Unresolved.Clear(); ledger.Invalidate(); canAmend = false;
                    Add(coordinator.Name, "기준 변경", decision.Reason!, neon.SessionId, coordinator);
                    next = instructions + "\n새 완료 기준을 검증하세요: " + JsonSerializer.Serialize(ledger.Criteria); continue;
                }
                if (decision.Action is "reply" or "finish" or "blocked")
                {
                    if (decision.Action == "finish" && ledger != null)
                    {
                        foreach (var j in pending.Where(j => j.Optional)) { j.MergeStatus = "deferred"; j.Detail = "필수 조건 충족 · 선택 사항 보류"; }
                        ledger.Closed = true;
                    }
                    chat.Status = decision.Action == "blocked" || ledger is { Closed: false } ? "미해결" : "완료";
                    var notice=decision.Notification;
                    string? Excerpt(string name)=>notice.ValueKind==JsonValueKind.Object && notice.TryGetProperty(name,out var value) &&
                        value.ValueKind==JsonValueKind.String ? value.GetString() : null;
                    var summary=Excerpt("summary");
                    var question=Excerpt("question");
                    Add(coordinator.Name, decision.Action switch { "reply" => "직접 답변", "finish" => "최종 보고", _ => "미해결 보고" }, decision.Report, neon.SessionId, coordinator,
                        summary==null && question==null ? null : new(summary,question));
                    return;
                }
                if (ledger == null)
                {
                    ledger = new() { Goal = message };
                    request.Run = ledger;
                }
                request.RunId = ledger.Id;
                foreach (var input in chat.Messages.Where(m => m.RunId == null && m.InputId != null && userUpdates.Any(u => u.Id == m.InputId)))
                    input.RunId = ledger.Id;
                if (ledger.Criteria.Length == 0 && decision.Criteria != null) ledger.Criteria = decision.Criteria;
                if (decision.Action == "supersede")
                {
                    var old = pending.Single(j => j.Id == decision.ProposalIds![0]); old.MergeStatus = "superseded"; old.Detail = decision.Report; ledger.Invalidate();
                    Add(coordinator.Name, "수정안 대체", decision.Report, neon.SessionId, coordinator); next = instructions + "\n대체 적용 후 독립 검증을 수행하세요."; continue;
                }
                if (disposition)
                {
                    foreach (var j in selected) { j.MergeStatus = decision.Action == "discard" ? "rejected" : "deferred"; j.Detail = decision.Report; }
                    Add(coordinator.Name, "수정안 결정", decision.Report, neon.SessionId, coordinator);
                    next = instructions + "\n선택 결과 저장됨. 남은 수정안:\n" + EditManifest(Pending()); continue;
                }
                if (ledger.Assignments + jobs.Length > MaxWorkers || (writes || integrates) && ledger.Writes >= 8)
                { chat.Status = "미해결"; Add("실행기", "반복 한도", "이 실행의 위임 또는 수정 한도에 도달했습니다."); return; }
                bool parallel = jobs.Length > 1;
                bool review = jobs.Any(j => j.Action == "review");
                if (writes && review) { next = instructions + "\n독립 검증은 적용 후에 실행하세요."; if (++corrections >= 3) throw new InvalidDataException("검증 순서 오류"); continue; }
                if (writes || integrates || review && ledger.Criteria.Length > 0) await Detect();
                var reviewPaths = review ? VerificationPaths().Concat(jobs.Where(j=>j.Action=="review").SelectMany(j=>j.Paths??[])).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [];
                if(review && ledger.Criteria.Length>0)reviewWatch ??= new ProjectReviewWatch(chat.Project,stateDirectory);
                string? reviewContents=review && ledger.Criteria.Length>0 ? await workspace.Fingerprint(ct,reviewPaths) : null;
                string? reviewedState=reviewContents==null ? null : reviewWatch!.Stamp(reviewContents);
                step = integrates ? "수정안 통합" : parallel ? $"{worker.Name} · {jobs.Length}개 세션" :
                    jobs[0].AssignedModel!.Label + " · " + (jobs[0].Moonshot ? "문샷 · " : "") + Phase(jobs[0].Action);
                if (!Directory.Exists(chat.Project)) throw new DirectoryNotFoundException(chat.Project);
                if (writes || integrates)
                {
                    ledger.Invalidate(); ledger.Writes++; Save(); // Durable before any process can write.
                    var edits=integrates?selected:jobs.Where(j=>j.Action=="edit");
                    await baseline.IncludeAsync(chat.Project,edits.SelectMany(j=>j.Paths??[]),ct);
                }
                ledger.Assignments += jobs.Length;
                workers += jobs.Length;
                chat.Status = step + " 실행 중";
                if (!parallel && !integrates) ledger.Attempts.Add(jobs[0]);
                chat.Messages.Add(new(coordinator.Name, parallel ? "위임 · 병렬" : "위임 · " + (integrates ? "통합" : Phase(jobs[0].Action)), decision.Report,
                    neon.SessionId, Assignment: parallel ? null : jobs[0].Task)
                { Model = coordinator, WorkAction = writes || integrates ? "edit" : decision.Action, Workers = parallel ? jobs : null, RunId = ledger.Id });
                Save();
                var reports = new List<ChatLine>();
                string batchId = Guid.NewGuid().ToString("N");
                async Task Apply(WorkerRun j)
                {
                    try { await workspace.Apply(j, ledger, Save, ct); j.MergeStatus = "applied"; j.Detail = "프로젝트 파일 반영 확인"; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        j.MergeStatus = "conflict";
                        j.Detail = "통합 보류 · " + ex.Message;
                        if(ex is UnauthorizedAccessException)Add("실행기","권한 확인 필요",ex.Message);
                    }
                    Save();
                }
                if (integrates)
                {
                    foreach (var j in selected) j.Adopted = true;
                    Save();
                    foreach (var j in selected) await Apply(j);
                    Add("실행기", "통합 결과", string.Join("\n", selected.Select(j => j.Title + " · " + j.Detail)));
                }
                else
                {
                    observations.Clear();
                    activeDecisionPending = false;
                    long reviewRevision = planningRevision;
                    try
                    {
                        var briefs = jobs.Select(j => WorkerBrief(j, request.Changes, ledger.Unresolved)).ToArray();
                        var reviewCopies = new Dictionary<string, ProjectWorkspace>();
                        for (int i = 0; i < jobs.Length; i++)
                        {
                            if (jobs[i].Action == "edit")
                            {
                                await workspace.Prepare(jobs[i], ct);
                                briefs[i] += "\n현재 폴더에는 담당 파일의 작업본만 있습니다. 추가 문맥, 저장소 지침, Git 상태는 다음 원본 프로젝트에서 읽으세요: " + chat.Project +
                                    "\n담당 파일은 현재 폴더의 동일 상대 경로에서 수정하세요. 프로젝트 전체 복사나 동기화는 필요 없습니다. Git 인덱스와 Perforce CL은 Orche가 관리합니다.";
                            }
                            if (jobs[i].Action == "review" && jobs[i].Paths is {Length:>0} && ledger.Criteria.Any(c => c.Kind == "command"))
                            {
                                var job = jobs[i];
                                await workspace.Prepare(job, ct, reviewPaths);
                                var copy = workspace.ValidationCopy(job);
                                if (await copy.Fingerprint(ct, reviewPaths) != reviewContents) throw new IOException("검증 입력 파일과 대상 프로젝트 상태가 다릅니다.");
                                reviewCopies[job.Id] = copy; job.IsolatedCheck = true;
                                briefs[i] += "\n현재 폴더에는 명시한 검증 입력과 수정 대상 파일만 있습니다. 계획한 명령을 여기서 실행하세요. 누락된 의존성으로 검사가 생략되면 unverified로 보고하세요. 빌드 산출물을 생성할 수 있으며 소스는 수정하지 마세요.";
                            }
                            else if(jobs[i].Action=="review" && ledger.Criteria.Any(c=>c.Kind=="command"))
                            {
                                var job=jobs[i];
                                await workspace.Prepare(job,ct);
                                job.ReviewProject=chat.Project;
                                briefs[i]+="\n지정된 모든 명령의 작업 디렉터리(workdir)를 원본 프로젝트 "+chat.Project+" 로 설정하세요. "+
                                    "원본은 읽기 전용이고, 쓰기 가능한 빌드 출력 폴더 ORCHE_VERIFY_OUTPUT은 "+job.WorkingDirectory+" 입니다. "+
                                    "프로젝트 지침도 원본에서 읽으세요. 실제로 실행하지 못한 검사는 unverified로 보고하세요.";
                            }
                            else if(jobs[i].Action=="review")briefs[i]+="\n원본 프로젝트에서 읽기 전용으로 검증하세요. 실제로 실행하지 못한 검사는 unverified로 보고하세요.";
                            if (jobs[i].Action == "review" && ledger.Criteria.Length > 0)
                                briefs[i] += "\n고정된 실행 기준입니다. checks의 criterion은 id 그대로 쓰세요. command는 정확한 명령을 프로젝트 루트에서 실행하세요.\n" + JsonSerializer.Serialize(ledger.Criteria);
                        }
                        Begin(step + " 중", parallel ? $"{jobs.Length}개 세션 시작" : "작업자 첫 응답 대기",worker);
                        await foreach (var ev in WorkerBatch.Execute(jobs, briefs, chat.Project, AllFiles(), control, ct))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (ev.Wake) { await ConsiderActive(jobs); continue; }
                            var job = jobs[ev.Index];
                            if (ev.Detail != null) { job.Status = "실행 중"; job.Detail = ev.Detail; Detail(job.Title + " · " + ev.Detail); continue; }
                            if (ev.Session != null) { job.SessionId = ev.Session; job.TurnId = ev.Turn ?? job.TurnId; Save(); if (ev.Turn != null && activeDecisionPending) await ConsiderActive(jobs); continue; }
                            if (ev.Cancelled) { job.Status = "중지됨"; job.Detail = "요청이 중지됐습니다."; Save(); continue; }
                            bool success = ev.Answer != null;
                            string report = ev.Answer?.Report ?? ev.Error ?? "작업 보고 없음";
                            var evidence = success && job.Action == "review" ? ReadReview(report) : default;
                            if (evidence.Report != null) report = evidence.Report;
                            if (success && job.Action == "edit")
                            {
                                await workspace.Seal(job, ct);
                                job.MergeStatus = "pending"; ledger.Proposals.Add(job.Id); Save();
                                if (planningRevision != control.Revision) job.RequiresSelection = true;
                                else if (!parallel && !job.Optional) { job.Adopted = true; Save(); await Apply(job); }
                            }
                            if (success && job.Action == "review" && evidence.Checks is { Length: > 0 } && reviewedState != null)
                            {
                                if (reviewCopies.TryGetValue(job.Id, out var copy) && await copy.Fingerprint(ct, reviewPaths) != reviewContents)
                                    evidence.Checks = evidence.Checks.Select(c => new ReviewCheck(c.Criterion, "unverified", "검증용 사본의 입력 파일이 변경되었습니다.")).ToArray();
                                if (reviewRevision == control.Revision) ledger.Record(ev.Answer!, evidence.Checks, reviewedState, job.ReviewProject ?? job.WorkingDirectory ?? chat.Project);
                                evidence.Checks = evidence.Checks.Select(c => ledger.Evidence.LastOrDefault(e => e.Id == c.Criterion && e.State == reviewedState) is { } observed ?
                                    new ReviewCheck(c.Criterion, observed.Status, observed.Evidence) : c).ToArray();
                            }
                            var retryKey = job.Action + "/" + job.Title;
                            if (success && (job.Action != "review" || evidence.Checks is { Length: > 0 })) ledger.Failures.Remove(retryKey); else if (!job.Optional) ledger.Failures.Add(retryKey);
                            job.Status = success ? "완료" : "실패";
                            job.Detail = job.MergeStatus switch { "applied" => "프로젝트 파일 반영 확인", "pending" => "수정안 준비 · 통합 대기", "conflict" => job.Detail, _ => success ? "보고 도착" : report };
                            var line = new ChatLine(Phase(job.Action) + " · " + job.AssignedModel!.Label, success ? "작업 보고" : "작업 실패", report,
                                job.SessionId, Assignment: job.Task)
                            {
                                Model = job.AssignedModel,
                                WorkAction = job.Action,
                                WorkerId = job.Id,
                                WorkerTitle = job.Moonshot ? "문샷 · " + job.Title : parallel || decision.Title != null ? job.Title : null,
                                BatchId = batchId,
                                Checks = evidence.Checks,
                                RunId = ledger.Id
                            };
                            reports.Add(line); chat.Messages.Add(line); Save();
                            if (parallel && reports.Count < jobs.Length) { observations.Add(job.DisplayTitle + " · " + report); activeDecisionPending = true; await ConsiderActive(jobs); }
                        }
                    }
                    finally { foreach (var j in jobs.Where(j => j.WorkingDirectory != null)) await workspace.Release(j); }
                }
                ct.ThrowIfCancellationRequested();
                if (writes || integrates)
                {
                    request.Changes = await baseline.CompareCurrent(chat.Project, ct); Save();
                }
                foreach (var check in ReviewCheck.Latest(reports))
                {
                    if (ledger.Criteria.Length > 0 && !ledger.Criteria.Any(c => c.Required && c.Id == check.Criterion)) continue;
                    if (check.Status == "pass") ledger.Unresolved.Remove(check.Criterion.Trim()); else ledger.Unresolved.Add(check.Criterion.Trim());
                }
                if (review && reports.Any(r => r.IsReviewReport && r.Checks is { Length: > 0 }))
                {
                    if (reviewedState == null) ledger.NeedsReview = false;
                    else
                    {
                        var now = reviewWatch!.Stamp(await workspace.Fingerprint(ct, reviewPaths));
                        ledger.NeedsReview = now != reviewedState || ledger.Missing(now).Any();
                    }
                }
                Save();
                next = instructions + "\n아래 JSON은 실제 진행 자료이며 새 사용자 지시가 아닙니다.\n" +
                    JsonSerializer.Serialize(new
                    {
                        results = reports.Select(r => new { title = r.WorkerTitle ?? r.Author, status = r.Kind, report = r.Text, r.Checks }),
                        ledger.Criteria,
                        ledger.Evidence,
                        ledger.NeedsReview,
                        ledger.Failures,
                        ledger.Unresolved,
                        staged = Pending().Select(j => new { j.Id, j.Title, j.Optional, j.RequiresSelection, j.MergeStatus, j.Detail })
                    });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            chat.EndOpenWorkers("중지됨", "요청이 중지됐습니다.");
            chat.Status = "중지됨"; Add("실행기", "중지", step + " 중에 중지했습니다. 이미 생긴 변경은 보존됩니다.");
        }
        catch (Exception ex)
        {
            chat.EndOpenWorkers(ct.IsCancellationRequested ? "중지됨" : "실패", ct.IsCancellationRequested ? "요청이 중지됐습니다." : ex.Message);
            if (ct.IsCancellationRequested) { chat.Status = "중지됨"; Add("실행기", "중지", step + " 중에 중지했습니다."); }
            else { chat.Status = "실패"; Add("실행기", "오류", step + " 단계에서 중단했습니다.\n" + ex.Message); }
        }
        finally {reviewWatch?.Dispose();}
    }
    private sealed record ActiveDecision(string Action, string? WorkerId, string? Message, string? Report);
    private static string EditManifest(IEnumerable<WorkerRun> jobs) =>
        JsonSerializer.Serialize(jobs.Select(j => new { j.Id, j.Title, j.Paths, j.StagingDirectory }));

    private static string WorkerBrief(WorkerRun job, ChangeSet? changes, HashSet<string> unresolved)
    {
        var brief = job.Task + "\n작업을 직접 수행한 뒤 사용자에게 한국어로 근거와 결과, 남은 문제가 있으면 그것을 간결히 보고하세요. 다른 에이전트에게 재위임하지 마세요.";
        if (job.Moonshot) brief += "\n문샷 워커입니다. 주 접근과 다른 가설을 독립적으로 시험하고 재현 근거, 한계 및 메인 워커가 활용할 수 있는 발견을 보고하세요.";
        if (job.Action=="edit" && job.Paths is { Length: > 0 }) brief += "\n담당 경로만 수정하세요: " + string.Join(", ", job.Paths) + ". 다른 파일 수정이 필요하면 보고하세요.";
        if (job.Action=="review" && job.Paths is { Length: > 0 }) brief += "\n검증 입력 파일: " + string.Join(", ", job.Paths);
        bool review = job.Action == "review";
        if (review && changes is { State: "captured" } delta)
        {
            var summary = new { total = delta.FileCount, delta.Note, files = delta.Files.Take(100).Select(f => new { f.Path, f.Kind, f.Added, f.Removed }) };
            brief += "\n앱에서 첫 수정 전과 마지막 수정 후를 직접 비교한 기록입니다. 최대 100개 경로를 전달합니다. 변경 범위의 보조 근거로 사용하고, 결과물은 직접 열어 검증하세요. 512 KiB 초과 파일은 크기·시각 비교이며 캐시 및 연결 경로는 제외됩니다. " + JsonSerializer.Serialize(summary);
        }
        if (review && unresolved.Count > 0)
            brief += "\n이전 검증의 미해결 기준도 직접 다시 확인하세요. 각 criterion 이름을 그대로 사용하세요: " + JsonSerializer.Serialize(unresolved);
        if (review) brief += "\n최종 응답은 JSON 객체 하나로 작성하세요. report에는 사용자가 읽을 실제 검증 보고를, checks에는 검사한 각 기준을 넣으세요. 형식: {\"report\":\"...\",\"checks\":[{\"criterion\":\"기준\",\"status\":\"pass 또는 fail 또는 unverified\",\"evidence\":\"직접 확인한 근거 또는 미확인 이유\"}]}";
        if (review) brief += "\nchecks에는 이 사용자 요청의 완료를 결정하는 기준만 넣으세요. 범위 밖 참고 사항과 관찰의 한계는 report에 따로 설명하세요. 실제 완료 기준을 확인하지 못했다면 unverified로 남기세요.";
        return brief;
    }
    private static (string? Report, ReviewCheck[]? Checks) ReadReview(string raw)
    {
        var value = raw.Trim();
        if (value.StartsWith("\x60\x60\x60") && value.EndsWith("\x60\x60\x60") && value.IndexOf('\n') is int start && start >= 0)
            value = value[(start + 1)..^3].Trim();
        try
        {
            using var doc = JsonDocument.Parse(value);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("report", out var body) ||
                body.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(body.GetString())) return default;
            if (!root.TryGetProperty("checks", out var items)) return (body.GetString(), null);
            var checks = items.Deserialize<ReviewCheck[]>(IgnoreCase);
            if (checks == null || checks.Any(c => c is null || string.IsNullOrWhiteSpace(c.Criterion) ||
                string.IsNullOrWhiteSpace(c.Evidence) || c.Status is not ("pass" or "fail" or "unverified"))) return (body.GetString(), null);
            return (body.GetString(), checks);
        }
        catch (JsonException) { return default; }
    }
    private static Decision? Parse(string raw)
    {
        string value = raw.Trim();
        if (value.StartsWith("```") && value.EndsWith("```") && value.IndexOf('\n') is int start && start >= 0)
            value = value[(start + 1)..^3].Trim();
        try
        {
            var d = JsonSerializer.Deserialize<Decision>(value, IgnoreCase);
            if (d == null || string.IsNullOrWhiteSpace(d.Report) || (d.Action != "parallel" && d.Tasks is { Length: > 0 })) return null;
            return d.Action switch
            {
                "parallel" when d.Tasks is { Length: >= 2 and <= WorkerBatch.MaxParallel } && d.Tasks.All(t => t != null && !string.IsNullOrWhiteSpace(t.Title)) => d,
                "reply" when string.IsNullOrWhiteSpace(d.Task) => d,
                "finish" or "blocked" or "discard" or "defer" or "supersede" or "amend" => d,
                "inspect" or "edit" or "review" or "integrate" when !string.IsNullOrWhiteSpace(d.Task) => d,
                _ => null
            };
        }
        catch (JsonException) { return null; }
    }
}
