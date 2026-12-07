using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class SteeringCases
{
    private const string PrivateArray = "[{\"action\":\"edit\",\"task\":\"private\"";
    private static bool ContinueWithReport(string? mode) => mode is "continue-action-first" or "continue-report-first";
    private static bool ActiveKeyCase(string? mode) => mode is "mixed-keys" or "duplicate-action";
    private static bool LateEdit(string? mode) => mode == "lateedit" || ContinueWithReport(mode) || ActiveKeyCase(mode);

    public static async Task Coordinator()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        int turn = 0;
        var mode = Environment.GetEnvironmentVariable("ORCHE_STEER_TEST");
        bool lateEdit = LateEdit(mode);
        var state = Environment.GetEnvironmentVariable("ORCHE_TEST_STATE")!;
        string[] Candidates(string prompt)
        {
            foreach (string line in prompt.Split('\n').Where(l => l.StartsWith('{')))
            {
                var json = JsonNode.Parse(line);
                if (json?["staged"] is JsonArray staged) return staged.Select(j => (string)j!["Id"]!).ToArray();
            }
            return [];
        }
        while (await Console.In.ReadLineAsync() is string line)
        {
            var req = JsonNode.Parse(line)!;
            if (RoutingCases.AnswerRuleExtraction(req)) continue;
            object result = new { sessionId = "leader", configOptions = new[] { new { id = "model", currentValue = ModelChoice.DefaultCoordinator.Id } } };
            if ((string?)req["method"] == "initialize") result = new { agentCapabilities = new { loadSession = true } };
            if ((string?)req["method"] == "session/prompt")
            {
                var prompt = (string)req["params"]!["prompt"]![0]!["text"]!;
                if (mode == "progress-history")
                {
                    if (Path.GetFileName(Environment.CurrentDirectory) == "progress-translation")
                    {
                        File.AppendAllText(Path.Combine(state, "translations.log"), "translate\n");
                        if (File.Exists(Path.Combine(state,"hold-translation")))
                            while (!File.Exists(Path.Combine(state,"release-translation"))) await Task.Delay(25);
                        SendMessage(File.Exists(Path.Combine(state, "fail-translation")) ? "Unavailable" : "세션이 대기열을 소유하는지 확인하고 있습니다.");
                    }
                    else
                    {
                        if(File.Exists(Path.Combine(state,"hold-translation")))
                        {
                            Send("agent_thought_chunk",new {type="text",text="대기열을 살펴보고 있습니다.\n"});
                            while(!File.Exists(Path.Combine(state,"next-note")))await Task.Delay(25);
                        }
                        Send("agent_thought_chunk", new { type = "text", text = "Checking whether the session owns the queue." });
                        if (File.Exists(Path.Combine(state, "hold-answer")))
                            while (!File.Exists(Path.Combine(state, "release-answer"))) await Task.Delay(25);
                        SendMessage("대기열 검토를 마쳤습니다.");
                    }
                    Console.WriteLine(JsonSerializer.Serialize(new { id = (int)req["id"]!, result = new { stopReason = "end_turn" } }));
                    continue;
                }
                if(mode=="active-conversation")
                {
                    if(prompt.StartsWith("ORCHE_ACTIVE_TURNS"))
                    {
                        if(prompt.Contains("이유를 설명해줘"))SendMessage("원래 목표의 이유입니다.");
                        else if(prompt.Contains("전제를 별도로 확인해줘"))SendMessage("""{"action":"inspect","title":"목표 검토","task":"check-goal","report":"전제를 별도 세션에서 확인합니다."}""");
                        else SendMessage("""{"action":"continue"}""");
                    }
                    else if(turn++==0)SendMessage("""{"action":"inspect","title":"기존 조사","task":"hold-original","report":"조사 시작"}""");
                    else SendMessage(prompt.Contains("original done") ? """{"action":"finish","report":"모두 종합했습니다."}""" : "잘못된 결과");
                    Console.WriteLine(JsonSerializer.Serialize(new {id=(int)req["id"]!,result=new {stopReason="end_turn"}}));
                    continue;
                }
                if (mode is "cr-json" or "cr-unclosed")
                {
                    string fence = " \t```json \t\r{\"action\":\"reply\",\"report\":\"ok\"}";
                    SendMessage(turn++ == 0 ? fence + (mode == "cr-json" ? "\r \t``` \t" : "") :
                        prompt.Contains("유효한 JSON 결정을 반환하세요.") ? "retried" : "unexpected retry");
                    Console.WriteLine(JsonSerializer.Serialize(new { id = (int)req["id"]!, result = new { stopReason = "end_turn" } }));
                    continue;
                }
                if (mode == "indented-command")
                {
                    if (turn++ == 0)
                        SendMessage(" ```orche\n{\"action\":\"edit\",\"task\":\"private\",\"report\":\"ok\"}\n```");
                    else
                        SendMessage(prompt.Contains("직전 결정은 실행되지 않았습니다. 수정 전 필수 완료 기준(criteria)과 검증 방법이 필요합니다.")
                            ? "edit parsed" : "unexpected decision");
                    Console.WriteLine(JsonSerializer.Serialize(new { id = (int)req["id"]!, result = new { stopReason = "end_turn" } }));
                    continue;
                }
                if (mode is "array-stream" or "array-buffered")
                {
                    if (turn++ == 0)
                        foreach (char c in PrivateArray) SendMessage(c.ToString());
                    else
                        SendMessage(prompt.Contains("유효한 JSON 결정을 반환하세요.")
                            ? "재시도 확인" : "검증 오류 누락");
                    Console.WriteLine(JsonSerializer.Serialize(new { id = (int)req["id"]!, result = new { stopReason = "end_turn" } }));
                    continue;
                }
                void Send(string kind, object content, string? text = null) => Console.WriteLine(JsonSerializer.Serialize(new
                {
                    method = "session/update", @params = new { sessionId = "leader", update = new { sessionUpdate = kind, content, text } }
                }));
                if (mode == "thought-wire")
                {
                    Send("agent_thought_chunk", new { }, "fallback");
                    SendMessage("public");
                    Send("agent_thought_chunk", new { text = 123 }, " tail");
                    Console.WriteLine(JsonSerializer.Serialize(new { id = (int)req["id"]!, result = new { stopReason = "end_turn" } }));
                    continue;
                }
                if (mode is "stream" or "stream-steer" or "stream-cross-thread" or "stream-cancel")
                {
                    bool obsolete = mode != "stream" && turn++ == 0;
                    string prefix = obsolete ? "discarded" : "final";
                    void Chunk(string text) => Send("agent_message_chunk", new { type = "text", text });
                    Chunk("");
                    Send("plan", new[] { "opaque plan data" });
                    Send("agent_thought_chunk", new { type = "text", text = "private thought" }, "unused fallback");
                    Chunk("{\"action\":\"reply\",\"rep");
                    Chunk("ort\":\"" + prefix);
                    var ack = Path.Combine(state, prefix + ".ack");
                    if (obsolete)
                        while (!File.Exists(ack)) await Task.Delay(10);
                    Send("AGENT_THOUGHT_CHUNK", new { type = "text", text = "" }, "more thought");
                    Send("status", new { type = "text", text = "working" });
                    Chunk(" report");
                    // end_turn depends on observing the preview, so a buffered replay cannot pass.
                    while (!File.Exists(ack)) await Task.Delay(10);
                    Chunk("\"}");
                    Console.WriteLine(JsonSerializer.Serialize(new { id = (int)req["id"]!, result = new { stopReason = "end_turn" } }));
                    continue;
                }
                object decision;
                if (prompt.StartsWith("ORCHE_ACTIVE_TURNS"))
                {
                    var targets = JsonNode.Parse(prompt.Split('\n')[^1])!.AsArray();
                    var primary = targets.FirstOrDefault(n => (string?)n!["title"] == "primary");
                    if (mode == "stale" && primary != null)
                    {
                        File.WriteAllText(Path.Combine(state, "release"), "ok");
                        while (!File.Exists(Path.Combine(state, "ended"))) await Task.Delay(15);
                        await Task.Delay(150);
                    }
                    if (mode == "replace" && !prompt.Contains("BLUE"))
                    {
                        File.WriteAllText(Path.Combine(state, "routing"), "ok");
                        while (!File.Exists(Path.Combine(state, "updated"))) await Task.Delay(15);
                    }
                    decision = primary != null && prompt.Contains("CACHE_KEY") && (mode != "ui" || prompt.Contains("BLUE")) ? new
                    {
                        action = "steer",
                        workerId = (string)primary["id"]!,
                        message = "Use CACHE_KEY" + (prompt.Contains("BLUE") ? " with BLUE" : ""),
                        report = "Transfer finding"
                    } : (object)new { action = "continue" };
                }
                else if (lateEdit && ++turn == 1) decision = new
                {
                    action = "edit",
                    task = "late-edit",
                    title = "late",
                    report = "draft",
                    paths = new[] { "result.txt" },
                    criteria = new[] { new { id = "cache", kind = "review", method = "inspect" } }
                };
                else if (lateEdit && Candidates(prompt).Length > 0) decision = new { action = "discard", proposalIds = Candidates(prompt), report = "The user withdrew this edit" };
                else if (lateEdit) decision = new { action = "blocked", report = "Stopped after withdrawal" };
                else if (mode == "stale" && turn >= 1) decision = new { action = "blocked", report = prompt.Contains("활성 턴에 전달하지 못한") ? "saw-target-ended" : "missing direction" };
                else decision = (++turn) switch
                {
                    1 => new
                    {
                        action = "parallel",
                        report = "one implementer and one investigator",
                        criteria = new[] { new { id = "cache", kind = "review", method = "Independently inspect result.txt" } },
                        tasks = new object[] { new { title = "primary", action = "edit", task = "primary", paths = new[] { "result.txt" } }, new { title = "scout", action = "inspect", task = "scout" } }
                    },
                    2 => new { action = "integrate", task = "apply", report = "apply change", proposalIds = Candidates(prompt) },
                    3 => new { action = "review", task = "verify", report = "verify applied change" },
                    _ => new { action = "finish", report = "Completed with the scout's finding." }
                };
                void SendMessage(string chunk) => Console.WriteLine(JsonSerializer.Serialize(new
                {
                    method = "session/update",
                    @params = new
                    {
                        sessionId = "leader",
                        update = new
                        {
                            sessionUpdate = "agent_message_chunk",
                            content = new { type = "text", text = chunk }
                        }
                    }
                }));
                string json = JsonSerializer.Serialize(decision);
                if (mode == "active-stream" && prompt.StartsWith("ORCHE_ACTIVE_TURNS") && json.Contains("Transfer finding"))
                {
                    int reportStart = json.IndexOf("Transfer finding", StringComparison.Ordinal);
                    SendMessage("");
                    SendMessage(json[..reportStart] + "Transfer");
                    SendMessage(" finding");
                    // Hold back the closing JSON and end_turn until progress observes the draft.
                    while (!File.Exists(Path.Combine(state, "active.ack"))) await Task.Delay(10);
                    SendMessage(json[(reportStart + "Transfer finding".Length)..]);
                }
                else if (ActiveKeyCase(mode) && prompt.StartsWith("ORCHE_ACTIVE_TURNS"))
                {
                    Send("agent_thought_chunk", new { type = "text", text = "internal thought" });
                    string prefix = mode == "mixed-keys"
                        ? """{"Action":"steer","Report":"draft","message":"go"}"""
                        : "{\"action\":\"steer\",\"report\":\"draft\",\"action\":";
                    foreach (char c in prefix) SendMessage(c.ToString());
                    while (!File.Exists(Path.Combine(state, "active.ack"))) await Task.Delay(10);
                    if (mode == "duplicate-action")
                    {
                        while (!File.Exists(Path.Combine(state, "clear.ack"))) await Task.Delay(10);
                        SendMessage("\"continue\"}");
                    }
                }
                else if (ContinueWithReport(mode) && prompt.StartsWith("ORCHE_ACTIVE_TURNS"))
                {
                    string response = mode == "continue-action-first"
                        ? """{"action":"continue","report":"draft"}"""
                        : """{"report":"draft","action":"continue"}""";
                    foreach (char c in response) SendMessage(c.ToString());
                }
                else if (mode == "steer-report-first" && prompt.StartsWith("ORCHE_ACTIVE_TURNS") && json.Contains("Transfer finding"))
                {
                    SendMessage("{\"report\":\"Transfer finding\",\"action\":\"StEeR");
                    SendMessage("\"");
                    while (!File.Exists(Path.Combine(state, "active.ack"))) await Task.Delay(10);
                    var fields = JsonSerializer.SerializeToNode(decision)!.AsObject();
                    SendMessage(",\"workerId\":" + fields["workerId"]!.ToJsonString() + ",\"message\":" + fields["message"]!.ToJsonString() + "}");
                }
                else SendMessage(json);
                result = new { stopReason = "end_turn" };
            }
            Console.WriteLine(JsonSerializer.Serialize(new { id = (int)req["id"]!, result }));
        }
    }
    private static void VerifyExtractor()
    {
        var extractor = new StreamingReportExtractor();
        void Feed(string raw, string expected)
        {
            foreach (char c in raw) extractor.Append(c.ToString());
            if (extractor.CurrentReport != expected) throw new Exception("Unexpected report after " + raw);
        }
        Feed(" \n\x60\x60\x60json\r\n" + """{"tasks":[{"report":"ignored"}],"meta":{"report":"ignored"},"action":"reply","rep""", "");
        if (extractor.HasReport) throw new Exception("Nested report matched");
        Feed("ort\":\"A\\n\\\"\\\\\\/\\b\\f\\r\\t\\uD55", "A\n\"\\/\b\f\r\t");
        const string decoded = "A\n\"\\/\b\f\r\t한";
        Feed("C\\uD83D\\uDE0", decoded);
        Feed("0", decoded + "😀");
        Feed("\",\"report\":\"later\"}\n\x60\x60\x60", "later");
        if (!extractor.HasReport) throw new Exception("Missing report");
        var first = new StreamingReportExtractor();
        first.Append("""{"report":"first","action":"reply"}""");
        var array = new StreamingReportExtractor();
        array.Append("""[{"report":"nested"}]""");
        if (first.CurrentReport != "first" || array.HasReport) throw new Exception("Root field selection failed");
        foreach (bool reportFirst in new[] { false, true })
        {
            var stream = new StreamingReportExtractor();
            string prefix = "{\"meta\":{\"action\":\"continue\"},\"tasks\":[{\"action\":\"steer\"}]," +
                (reportFirst ? "\"report\":\"draft\"," : "") + "\"act\\u0069on\":\"st\\u0065er\\\"\\uD83D\\uDE00";
            foreach (char c in prefix)
            {
                stream.Append(c.ToString());
                if (stream.CompletedAction != null) throw new Exception("Nested or incomplete action matched");
            }
            stream.Append("\"");
            if (stream.CompletedAction != "steer\"😀" || stream.CurrentReport != (reportFirst ? "draft" : ""))
                throw new Exception("Action was not decoded at its closing quote");
            foreach (char c in reportFirst ? "}" : ",\"report\":\"draft\"}") stream.Append(c.ToString());
            if (stream.CurrentReport != "draft") throw new Exception("Report lost after action");
        }
        foreach (var (json, expectedAction, expectedReport) in new[]
        {
            ("""{"Action":"steer","Report":"draft","message":"go"}""", "steer", "draft"),
            ("""{"action":"steer","report":"draft","action":"continue"}""", "continue", "draft"),
            ("""{"action":"continue","action":"steer","report":"draft"}""", "steer", "draft"),
            ("""{"action":"reply","report":"old","report":"new"}""", "reply", "new")
        })
        {
            var stream = new StreamingReportExtractor();
            foreach (char c in json) stream.Append(c.ToString());
            if (stream.CompletedAction != expectedAction || stream.CurrentReport != expectedReport)
                throw new Exception("Wrong final top-level fields: " + json);
        }
        var replacement = new StreamingReportExtractor();
        replacement.Append("""{"report":"old","action":"steer",""");
        if (replacement.CurrentReport != "old") throw new Exception("Missing initial report");
        replacement.Append("\"REPORT\":\"new\",\"Action\":\"");
        if (replacement.CurrentReport != "new" || replacement.CompletedAction != null)
            throw new Exception("Stale report snapshot or action during replacement");
        replacement.Append("continue\",\"ACTION\":null,\"report\":{\"Report\":\"ignored\"}}");
        if (replacement.CompletedAction != null || replacement.HasReport || replacement.CurrentReport != "")
            throw new Exception("Non-string replacement retained previous fields");

        var duplicateAction = new StreamingReportExtractor();
        duplicateAction.Append("{\"action\":\"steer\",\"report\":\"draft\",");
        foreach (string chunk in new[] { "\"Action\"", ":", "null}" })
        {
            duplicateAction.Append(chunk);
            if (duplicateAction.CompletedAction != null || !duplicateAction.HasReport || duplicateAction.CurrentReport != "draft")
                throw new Exception("Duplicate action retained the old action or changed the report after " + chunk);
        }

        var duplicateReport = new StreamingReportExtractor();
        duplicateReport.Append("{\"action\":\"steer\",\"report\":\"first\",");
        foreach (string chunk in new[] { "\"REPORT\"", ":" })
        {
            duplicateReport.Append(chunk);
            if (duplicateReport.HasReport || duplicateReport.CurrentReport != "" || duplicateReport.CompletedAction != "steer")
                throw new Exception("Duplicate report retained the old report or changed the action after " + chunk);
        }
        duplicateReport.Append("\"second\"}");
        if (!duplicateReport.HasReport || duplicateReport.CurrentReport != "second")
            throw new Exception("Missing replacement report");

        var nested = new StreamingReportExtractor();
        nested.Append("{\"action\":\"steer\",\"report\":\"draft\",");
        foreach (char c in "\"meta\":{\"action\":\"continue\",\"report\":\"nested\"}}")
        {
            nested.Append(c.ToString());
            if (nested.CompletedAction != "steer" || !nested.HasReport || nested.CurrentReport != "draft")
                throw new Exception("Nested key changed top-level fields");
        }
        Console.WriteLine("PASS incremental report extraction");
    }

    private static async Task VerifyStream(string project, string state, bool steer, bool crossThread, bool cancel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var control = new RunControl();
        var chat = new Conversation { Project = project };
        using var store = new ConversationStore(state);
        var events = new List<RunActivity>();
        string displayedPreview = "";
        void Progress(RunActivity activity)
        {
            events.Add(activity);
            if (cancel && activity.Thought == "private thought") deadline.Cancel();
            if (steer && activity is { Detail: "응답 작성 중", Preview: "discarded" })
            {
                if (crossThread)
                {
                    var post = Task.Run(() => control.Post("Use the final answer.", []));
                    if (!post.Wait(TimeSpan.FromSeconds(5)) || !post.Result)
                        throw new Exception("Cross-thread steering blocked in the preview callback");
                }
                else control.Post("Use the final answer.", []);
                if (events[^1] is not { Detail: "응답 처리 중", Preview: "", Thought: "" })
                    throw new Exception("Steering did not clear the preview before end_turn");
                if (!crossThread) File.WriteAllText(Path.Combine(state, "discarded.ack"), "");
            }
            // Apply the outer callback's draft after Post has delivered its concurrent clear.
            // The mock cannot end this turn until the displayed draft is cleared again.
            if (crossThread && displayedPreview == "discarded" && activity is { Detail: "응답 처리 중", Preview: "" })
                File.WriteAllText(Path.Combine(state, "discarded.ack"), "");
            displayedPreview = activity.Preview;
            if (activity is { Detail: "응답 작성 중", Preview: "final report" })
                File.WriteAllText(Path.Combine(state, "final.ack"), "");
        }
        bool leaked = false;
        void Save(Conversation c)
        {
            leaked |= c.Messages.Any(m => m.Text.Contains("discarded") || m.Text.Contains("thought") || m.Text == "final");
            store.Save(c);
        }
        await new WorkbenchRunner().Run(chat, "Answer directly", [], false, state, Save, deadline.Token, Progress, control);
        var notes = store.Load().Single().Messages.Where(m => m.ProgressNotes != null).ToList();
        if (notes.Count != (steer ? 2 : 1) || !notes[0].IsRequest ||
            notes[0].ProgressNotes!.Single().Original != (cancel || steer ? "private thought" : "private thoughtmore thought") ||
            steer && (notes[1].InputId == null || notes[1].ProgressNotes!.Single().Original != "private thoughtmore thought"))
            throw new Exception("Published progress did not stay with its own request or follow-up");
        if (cancel)
        {
            int index = events.FindIndex(e => e.Thought == "private thought");
            if (index < 0 || events.ElementAtOrDefault(index + 1) is not { Detail: "응답 처리 중", Preview: "", Thought: "" } ||
                events.Skip(index + 1).Any(e => e.Thought != "") || chat.Status != "중지됨" || leaked)
                throw new Exception("Cancelled thought was not cleared");
            Console.WriteLine("PASS coordinator thought cancellation");
            return;
        }
        var drafts = events.Where(e => e.Detail == "응답 작성 중").Select(e => e.Preview);
        string[] expected = steer ? ["discarded", "final", "final report"] : ["final", "final report"];
        int start = events.FindLastIndex(e => e.Detail == "상태 수신 중");
        var states = events.Skip(start + 1).Take(4).Select(e => (e.Detail, e.Preview));
        if (!events.Skip(start + 1).Take(4).Select(e => e.Thought).SequenceEqual(
            ["private thought", "private thought", "private thoughtmore thought", "private thoughtmore thought"]))
            throw new Exception("Coordinator thought chunks did not accumulate independently");
        if (start < 2 || events[start - 2].Detail != "지휘 모델 응답 대기" || events[start - 1].Detail != "응답 수신 중" ||
            !states.SequenceEqual([("추론 중",""), ("응답 작성 중","final"),
            ("추론 중","final"), ("응답 작성 중","final report")]) || !drafts.SequenceEqual(expected))
            throw new Exception("Unexpected stream progress: " + string.Join(", ", events.Select(e => e.Detail + "/" + e.Preview)));
        foreach (var terminal in expected.Where(s => s != "final"))
        {
            int index = events.FindIndex(e => e.Preview == terminal);
            if (events.ElementAtOrDefault(index + 1) is not { Preview: "", Thought: "" }) throw new Exception("Uncleared progress " + terminal);
        }
        if (leaked || store.Load().Single().Messages.Count(m => m.Text == "final report") != 1 ||
            chat.Messages.Count(m => m.Author == chat.Coordinator.Name) != 1)
            throw new Exception("Unexpected saved reports");
        Console.WriteLine("PASS coordinator streaming " + (crossThread ? "with cross-thread steering" : steer ? "with steering" : "through end_turn"));
    }

    private static async Task VerifyInvalidArray(string project, string state, bool withProgress)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new ConversationStore(state);
        var chat = new Conversation { Project = project };
        var events = new List<RunActivity>();
        await new WorkbenchRunner().Run(chat, "Answer directly", [], true, state, store.Save, deadline.Token,
            withProgress ? events.Add : null);
        var saved = store.Load().Single();
        if (withProgress && (!events.Any(e => e.Preview == "재시도 확인") ||
            events.Any(e => e.Preview.Contains('[') || e.Preview.Contains("private"))))
            throw new Exception("Invalid array escaped through streaming progress");
        if (saved.Messages.Last().Text != "재시도 확인" || saved.Messages.Any(m =>
            m.Text.Contains("private") || m.IsEditAssignment || m.Run?.Attempts.Any(j => j.Action == "edit") == true))
            throw new Exception("Invalid array was saved, dispatched, or failed to retry");
        Console.WriteLine("PASS invalid coordinator array with progress " + withProgress);
    }

    private static async Task VerifyIndentedCommand(string project, string state)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var store = new ConversationStore(state);
        var chat = new Conversation { Project = project };
        var previews = new List<string>();
        void Save(Conversation conversation)
        {
            if (conversation.Messages.Any(m => m.Text.Contains("private")))
                throw new Exception("Private command in saved conversation");
            store.Save(conversation);
        }
        await new WorkbenchRunner().Run(chat, "Answer directly", [], true, state, Save, deadline.Token,
            activity => previews.Add(activity.Preview));
        if (!previews.Where(p => p.Length != 0).Distinct().SequenceEqual(["ok", "edit parsed"]) ||
            store.Load().Single().Messages.Last().Text != "edit parsed")
            throw new Exception("Indented command failed edit validation or exposed its payload");
        Console.WriteLine("PASS single-chunk indented edit command through ACP");
    }

    public static async Task Verify(string root)
    {
        VerifyExtractor();
        string[] keys = ["NEON_WORKBENCH_AGY", "NEON_WORKBENCH_CODEX", "ORCHE_STEER_TEST", "ORCHE_TEST_STATE"];
        var previous = keys.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            Environment.SetEnvironmentVariable(keys[0], Environment.ProcessPath); Environment.SetEnvironmentVariable(keys[1], Environment.ProcessPath);
            foreach (var mode in new[] { "active-conversation", "progress-history", "cr-json", "cr-unclosed", "indented-command", "array-stream", "array-buffered", "thought-wire", "stream", "stream-steer", "stream-cross-thread", "stream-cancel", "active-stream", "steer-report-first", "continue-action-first", "continue-report-first", "mixed-keys", "duplicate-action", "scout", "user", "cancel", "stale", "replace", "lateedit" })
            {
                string project = Directory.CreateDirectory(Path.Combine(root, "steer-project-" + mode)).FullName;
                string state = Directory.CreateDirectory(Path.Combine(root, "steer-state-" + mode)).FullName;
                Environment.SetEnvironmentVariable(keys[2], mode); Environment.SetEnvironmentVariable(keys[3], state);
                if(mode=="active-conversation")
                {
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(22));
                    var chatTest=new Conversation{Project=project};
                    var channel=new RunControl();
                    int stage=0;
                    void During(Conversation c)
                    {
                        if(stage==0 && c.Messages.SelectMany(m=>m.Run?.Attempts??[]).Any(j=>j.TurnId!=null))
                        {stage++;channel.Post("이유를 설명해줘",[]);}
                        if(stage==1 && c.Messages.Any(m=>m.Kind=="진행 중 답변" && m.Text=="원래 목표의 이유입니다."))
                        {stage++;channel.Post("전제를 별도로 확인해줘",[]);}
                        if(stage==2 && c.Messages.Any(m=>m.Kind=="작업 보고" && m.Text=="독립 검토 결과"))
                        {stage++;File.WriteAllText(Path.Combine(state,"release"),"go");}
                    }
                    await new WorkbenchRunner().Run(chatTest,"조사해줘",[],false,state,During,timeout.Token,null,channel);
                    if(stage!=3 || chatTest.Status!="완료" || chatTest.Messages.Count(m=>m.Kind=="작업 보고")!=2)
                        throw new Exception("Active conversation lost original or delegated worker: "+chatTest.Messages.Last().Text);
                    Console.WriteLine("PASS direct conversation and independent review before original worker finished");
                    continue;
                }
                if (mode == "progress-history")
                {
                    using var history = new ConversationStore(state);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    var conversation = new Conversation { Project = project };
                    await new WorkbenchRunner().Run(conversation, "대기열 설명", [], false, state, history.Save, timeout.Token);
                    var savedChat = history.Load().Single();
                    var note = savedChat.Messages.Single(m => m.IsRequest).ProgressNotes!.Single();
                    if (note.Original != "Checking whether the session owns the queue." || note.Display.Contains("Checking"))
                        throw new Exception("Missing original progress or English in the default display");
                    string failure = Path.Combine(state,"fail-translation");
                    File.WriteAllText(failure,"");
                    await note.LocalizeAsync(state,()=>history.Save(savedChat),timeout.Token);
                    if (!note.Failed || note.LocalizedLength != 0) throw new Exception("Failed translation consumed its source");
                    File.Delete(failure);
                    await note.LocalizeAsync(state,()=>history.Save(savedChat),timeout.Token);
                    var reopened = history.Load().Single().Messages.Single(m=>m.IsRequest).ProgressNotes!.Single();
                    await reopened.LocalizeAsync(state,()=>throw new Exception("Repeated translation"),timeout.Token);
                    var native = new CoordinatorProgress { Original = "세션 상태를 확인하고 있습니다." };
                    await native.LocalizeAsync(state,()=>{},timeout.Token);
                    if (reopened.Display != "세션이 대기열을 소유하는지 확인하고 있습니다." || native.Display != native.Original ||
                        File.ReadAllLines(Path.Combine(state,"translations.log")).Length != 2)
                        throw new Exception("Korean progress, cached reopening or native fast path failed");
                    Console.WriteLine("PASS localized coordinator progress, retry, original and cached reopening");
                    continue;
                }
                if (mode == "thought-wire")
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    using var client = new NeonClient(project);
                    await client.Connect(project, null, ModelChoice.DefaultCoordinator, false, timeout.Token);
                    var updates = new List<NeonStreamUpdate>();
                    var answer = await client.Prompt("Answer", [], timeout.Token, updates.Add);
                    if (answer != "public" || !updates.SequenceEqual(
                        [new("thought", "fallback"), new("text", "public"), new("thought", " tail")]))
                        throw new Exception("Neon thought updates contaminated the answer or lost a chunk");
                    Console.WriteLine("PASS Neon thought fallback and answer isolation");
                    continue;
                }
                if (mode == "indented-command")
                {
                    await VerifyIndentedCommand(project, state);
                    continue;
                }
                if (mode is "array-stream" or "array-buffered")
                {
                    await VerifyInvalidArray(project, state, mode == "array-stream");
                    continue;
                }
                if (mode is "stream" or "stream-steer" or "stream-cross-thread" or "stream-cancel")
                {
                    await VerifyStream(project, state, mode is "stream-steer" or "stream-cross-thread", mode == "stream-cross-thread", mode == "stream-cancel");
                    continue;
                }
                using var store = new ConversationStore(state);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var chat = new Conversation { Project = project, UseProviderWorkerDefault=mode=="user" };
                if (mode is "cr-json" or "cr-unclosed")
                {
                    await new WorkbenchRunner().Run(chat, "Answer directly", [], true, state, store.Save, deadline.Token);
                    if (store.Load().Single().Messages.Last().Text != (mode == "cr-json" ? "ok" : "retried"))
                        throw new Exception("Unexpected decision for " + mode);
                    Console.WriteLine("PASS " + mode);
                    continue;
                }
                var input = new RunControl();
                var activities = new List<RunActivity>();
                void Progress(RunActivity activity)
                {
                    if ((ContinueWithReport(mode) || ActiveKeyCase(mode)) && activities.LastOrDefault()?.Stage.EndsWith(" · 실행 중 조정") == true &&
                        activity.Speaker == chat.Worker)
                        File.WriteAllText(Path.Combine(state, "release"), "ok");
                    activities.Add(activity);
                    if (ActiveKeyCase(mode) && activity.Stage.EndsWith(" · 실행 중 조정"))
                    {
                        if (activity.Preview == "draft") File.WriteAllText(Path.Combine(state, "active.ack"), "");
                        if (mode == "duplicate-action" && activity.Preview == "" && activities.ElementAtOrDefault(activities.Count - 2)?.Preview == "draft")
                            File.WriteAllText(Path.Combine(state, "clear.ack"), "");
                    }
                    if (activity.Preview == "Transfer finding")
                        File.WriteAllText(Path.Combine(state, "active.ack"), "");
                }
                bool triggered = false;
                string attachment = Path.Combine(state, "notes.txt");
                File.WriteAllText(attachment, "ATTACHED-VALUE");
                void Update() => input.Post(mode=="user"?"Use BLUE as well. 리뷰는 울트라로":"Use BLUE as well", [new("notes.txt", attachment, "text/plain")]);
                var replace = mode == "replace" ? Task.Run(async () =>
                {
                    while (!File.Exists(Path.Combine(state, "routing"))) await Task.Delay(15, deadline.Token);
                    Update(); File.WriteAllText(Path.Combine(state, "updated"), "ok");
                }) : Task.CompletedTask;
                void Save(Conversation c)
                {
                    if (mode == "active-stream" && c.Messages.Any(m => m.Text.Contains("Transfer") &&
                        (!m.Text.EndsWith("Transfer finding") || !File.Exists(Path.Combine(state, "active.ack")))))
                        throw new Exception("Unconfirmed active-turn report saved");
                    store.Save(c);
                    if (!triggered && LateEdit(mode) && c.Messages.SelectMany(m => m.Run?.Attempts ?? []).Any(j => j.TurnId != null))
                    {
                        triggered = true; input.Post("Discard the draft; leave result.txt untouched.", []);
                        if (mode == "lateedit") File.WriteAllText(Path.Combine(state, "release"), "ok");
                        return;
                    }
                    if (triggered || !c.Messages.Any(m => m.WorkerTitle == "scout" && m.Kind == "작업 보고")) return;
                    triggered = true;
                    if (mode == "user") Update();
                    if (mode == "cancel") { input.Stop(); deadline.Cancel(); }
                }
                await new WorkbenchRunner().Run(chat, "Investigate and fix", [], true, state, Save, deadline.Token,
                    mode is "active-stream" or "steer-report-first" || ContinueWithReport(mode) || ActiveKeyCase(mode) ? Progress : null, input);
                await replace;
                var saved = store.Load().Single();
                if (ActiveKeyCase(mode) && (!activities.Any(a => a.Stage.EndsWith(" · 실행 중 조정") && a.Detail == "추론 중") ||
                    activities.Any(a => a.Thought != "") || saved.Messages.Any(m => m.Text.Contains("internal thought"))))
                    throw new Exception("Internal steering thought isolation failed");
                if (mode == "duplicate-action")
                {
                    var adjustment = activities.Where(a => a.Stage.EndsWith(" · 실행 중 조정")).ToList();
                    int draft = adjustment.FindIndex(a => a.Preview == "draft");
                    if (draft < 0 || adjustment.ElementAtOrDefault(draft + 1) is not { Preview: "", Detail: "응답 수신 중" } ||
                        adjustment.Skip(draft + 2).Any(a => a.Preview != ""))
                        throw new Exception("Duplicate action failed to clear the draft and keep the preview empty");
                }
                if (mode == "active-stream")
                {
                    var display = TranscriptPresentation.FormatSteering(saved.Messages.Single(m => m.Kind == "진행 중 지시"));
                    if (display != new SteerDisplay("primary · Transfer finding", "primary · Use CACHE_KEY"))
                        throw new Exception("Steering public copy and private instruction mismatch");
                    int draft = activities.FindIndex(a => a.Preview == "Transfer");
                    if (draft < 3 || activities.Count <= draft + 3 ||
                        activities[draft - 1] is not { Detail: "응답 수신 중", Preview: "" } ||
                        activities[draft] is not { Detail: "응답 작성 중" } ||
                        activities[draft + 1] is not { Detail: "응답 작성 중", Preview: "Transfer finding" } ||
                        activities[draft + 2] is not { Detail: "응답 처리 중", Preview: "" } ||
                        activities[draft + 3] != activities[draft - 3] || activities[draft + 3].Speaker != chat.Worker ||
                        saved.Messages.Single(m => m.Kind == "진행 중 지시") is not
                            { Text: "primary · Use CACHE_KEY\nTransfer finding", Assignment: "primary · Use CACHE_KEY", WorkerTitle: "primary" })
                        throw new Exception("Active-turn stream, worker activity restoration or confirmed report mismatch");
                }
                if (ContinueWithReport(mode))
                {
                    int start = activities.FindIndex(a => a.Stage.EndsWith(" · 실행 중 조정"));
                    var adjustment = activities.Where(a => a.Stage.EndsWith(" · 실행 중 조정")).ToArray();
                    if (start < 1 || !adjustment.Select(a => a.Detail).SequenceEqual(["지휘 모델 응답 대기", "응답 수신 중"]) ||
                        adjustment.Any(a => a.Preview.Length != 0) || activities[start - 1].Speaker != chat.Worker ||
                        activities.ElementAtOrDefault(start + adjustment.Length) != activities[start - 1])
                        throw new Exception("Continue draft was displayed or worker activity was not restored: " + mode);
                }
                if (mode == "cancel")
                {
                    if (saved.Status != "중지됨" || File.Exists(Path.Combine(project, "result.txt")) || input.Post("late", [])) throw new Exception("cancelled turn revived");
                }
                else if (LateEdit(mode))
                {
                    var edit = saved.Messages.SelectMany(m => m.Run?.Attempts ?? []).Single(j => j.Action == "edit");
                    if (File.Exists(Path.Combine(project, "result.txt")) || edit.MergeStatus != "rejected") throw new Exception("outdated draft applied: " + saved.Messages.Last().Text);
                }
                else if (mode == "stale")
                {
                    if (saved.Messages.Last().Text != "saw-target-ended" || !saved.Messages.Any(m => m.Kind == "지시 전달 보류") || saved.Messages.Any(m => m.Kind == "진행 중 지시"))
                        throw new Exception("stale target was not handled: " + saved.Messages.Last().Text);
                }
                else if (saved.Status != "완료" || !saved.Messages.Any(m => m.Kind == "진행 중 지시" && m.Text.Contains("primary")) ||
                    !File.ReadAllText(Path.Combine(project, "result.txt")).Contains(mode is "user" or "replace" ? "BLUE" : "CACHE_KEY") ||
                    (mode is "user" or "replace") && (saved.Messages.Count(m => m.Kind == "추가 지시") != 1 || saved.Messages.Count(m => m.Kind == "진행 중 지시") != 1))
                    throw new Exception("steering failed: " + saved.Status + " " + saved.Messages.Last().Text);
                Console.WriteLine("PASS active-turn steering " + mode);
            }
        }
        finally { for (int i = 0; i < keys.Length; i++) Environment.SetEnvironmentVariable(keys[i], previous[i]); }
    }
}
