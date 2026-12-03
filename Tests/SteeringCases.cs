using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class SteeringCases
{
    public static async Task Coordinator()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        int turn = 0;
        var mode = Environment.GetEnvironmentVariable("ORCHE_STEER_TEST");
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
                else if (mode == "lateedit" && ++turn == 1) decision = new
                {
                    action = "edit",
                    task = "late-edit",
                    title = "late",
                    report = "draft",
                    paths = new[] { "result.txt" },
                    criteria = new[] { new { id = "cache", kind = "review", method = "inspect" } }
                };
                else if (mode == "lateedit" && Candidates(prompt).Length > 0) decision = new { action = "discard", proposalIds = Candidates(prompt), report = "The user withdrew this edit" };
                else if (mode == "lateedit") decision = new { action = "blocked", report = "Stopped after withdrawal" };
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
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    method = "session/update",
                    @params = new
                    {
                        sessionId = "leader",
                        update = new
                        {
                            sessionUpdate = "agent_message_chunk",
                            content = new { type = "text", text = JsonSerializer.Serialize(decision) }
                        }
                    }
                }));
                result = new { stopReason = "end_turn" };
            }
            Console.WriteLine(JsonSerializer.Serialize(new { id = (int)req["id"]!, result }));
        }
    }
    public static async Task Verify(string root)
    {
        string[] keys = ["NEON_WORKBENCH_AGY", "NEON_WORKBENCH_CODEX", "ORCHE_STEER_TEST", "ORCHE_TEST_STATE"];
        var previous = keys.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            Environment.SetEnvironmentVariable(keys[0], Environment.ProcessPath); Environment.SetEnvironmentVariable(keys[1], Environment.ProcessPath);
            foreach (var mode in new[] { "scout", "user", "cancel", "stale", "replace", "lateedit" })
            {
                string project = Directory.CreateDirectory(Path.Combine(root, "steer-project-" + mode)).FullName;
                string state = Directory.CreateDirectory(Path.Combine(root, "steer-state-" + mode)).FullName;
                Environment.SetEnvironmentVariable(keys[2], mode); Environment.SetEnvironmentVariable(keys[3], state);
                using var store = new ConversationStore(state);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var chat = new Conversation { Project = project, UseProviderWorkerDefault=mode=="user" };
                var input = new RunControl();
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
                    store.Save(c);
                    if (!triggered && mode == "lateedit" && c.Messages.SelectMany(m => m.Run?.Attempts ?? []).Any(j => j.TurnId != null))
                    {
                        triggered = true; input.Post("Discard the draft; leave result.txt untouched.", []);
                        File.WriteAllText(Path.Combine(state, "release"), "ok"); return;
                    }
                    if (triggered || !c.Messages.Any(m => m.WorkerTitle == "scout" && m.Kind == "작업 보고")) return;
                    triggered = true;
                    if (mode == "user") Update();
                    if (mode == "cancel") { input.Stop(); deadline.Cancel(); }
                }
                await new WorkbenchRunner().Run(chat, "Investigate and fix", [], true, state, Save, deadline.Token, control: input);
                await replace;
                var saved = store.Load().Single();
                if (mode == "cancel")
                {
                    if (saved.Status != "중지됨" || File.Exists(Path.Combine(project, "result.txt")) || input.Post("late", [])) throw new Exception("cancelled turn revived");
                }
                else if (mode == "lateedit")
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
