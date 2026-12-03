using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class CompletionCases
{
    private const string ProjectBuild = "cmd.exe /d /c dotnet build fixture.csproj --artifacts-path \"%ORCHE_VERIFY_OUTPUT%\" --nologo -v:q";
    public static async Task Run(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        var mode = Environment.GetEnvironmentVariable("ORCHE_REVIEW_CASE");
        void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
        void Assert(bool condition, string reason) { if (!condition) throw new Exception(reason); }
        if (args.FirstOrDefault() == "exec")
        {
            string prompt = await Console.In.ReadToEndAsync();
            string spec = prompt.Split('\n')[0].Trim();
            string result;
            if (spec == "write" || spec.StartsWith("stage-"))
            {
                string file = spec == "write" ? "code.txt" : spec["stage-".Length..] + ".txt";
                File.WriteAllText(file, "changed");
                result = "The assigned file changed.";
            }
            else if (spec is "build-check" or "root-check")
            {
                string argsForCheck = spec=="root-check" ? ProjectBuild["cmd.exe ".Length..] : "/d /c verify.cmd";
                var start = new ProcessStartInfo("cmd.exe", argsForCheck) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using var process = Process.Start(start)!;
                await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                Emit(new { type = "item.completed", item = new { type = "command_execution", command = "cmd.exe " + argsForCheck, exit_code = process.ExitCode } });
                if (mode == "tampered-check") File.AppendAllText("code.txt", "tampered");
                result = """{"report":"checked","checks":[{"criterion":"compile","status":"pass","evidence":"executed the requested command"}]}""";
            }
            else if (spec == "claim-applied")
            {
                var all = JsonNode.Parse(prompt.Trim().Split('\n')[^1])!.AsArray();
                result = JsonSerializer.Serialize(new { report = "Claimed applied", applied = all.Select(j => j!["Id"]!.GetValue<string>()), conflicts = Array.Empty<object>() });
            }
            else if (spec == "weak-review")
                result = """{"report":"Only checked the file name","checks":[{"criterion":"has_filename","status":"pass","evidence":"code.txt has a name"}]}""";
            else if (spec == "verify-a" && File.Exists("a.txt") && !File.Exists("b.txt")) result = """{"report":"Only A applied","checks":[{"criterion":"files","status":"pass","evidence":"read a.txt and checked absence of b.txt"}]}""";
            else if (spec == "inspect") result = "File exists.";
            else throw new Exception("Unexpected input: " + spec);
            Emit(new { type = "thread.started", thread_id = Guid.NewGuid().ToString("N") });
            Emit(new { type = "item.completed", item = new { type = "agent_message", text = result } });
            Emit(new { type = "turn.completed" });
            return;
        }
        if (args.FirstOrDefault() == "acp")
        {
            int turn = 0;
            while (await Console.In.ReadLineAsync() is string line)
            {
                var req = JsonNode.Parse(line)!;
                if (RoutingCases.AnswerRuleExtraction(req)) continue;
                object result = new { sessionId = "coordinator", configOptions = new[] { new { id = "model", currentValue = ModelChoice.DefaultCoordinator.Id } } };
                if ((string?)req["method"] == "initialize") result = new { agentCapabilities = new { loadSession = true } };
                if ((string?)req["method"] == "session/prompt")
                {
                    if (((string?)req["params"]!["prompt"]![0]!["text"])?.StartsWith("ORCHE_ACTIVE_TURNS") == true)
                    {
                        Emit(new { method = "session/update", @params = new { sessionId = "coordinator", update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = "{\"action\":\"continue\"}" } } } });
                        Emit(new { id = (int)req["id"]!, result = new { stopReason = "end_turn" } }); continue;
                    }
                    ++turn;
                    if (mode == "disconnect" && turn == 2) return;
                    object decision = (mode, turn) switch
                    {
                        ("build-check" or "tampered-check", 1) => new { action = "edit", paths = new[] { "code.txt" }, criteria = new[] { new { id = "compile", kind = "command", method = "cmd.exe /d /c verify.cmd" } }, report = "write and check", task = "write" },
                        ("build-check" or "tampered-check", 2) => new { action = "review", paths = new[] { "verify.cmd" }, report = "run verification", task = "build-check" },
                        ("root-check" or "root-change", 1) => new { action = "edit", paths = new[] { "code.txt" }, criteria = new[] { new { id = "compile", kind = "command", method = ProjectBuild } }, report = "write and check", task = "write" },
                        ("root-check" or "root-change", 2) => new { action = "review", report = "check original project", task = "root-check" },
                        ("disconnect" or "weak", 1) => new { paths = new[] { "code.txt" }, criteria = new[] { new { id = "build", kind = "command", method = "dotnet build" }, new { id = "regression", kind = "command", method = "dotnet test" } }, action = "edit", report = "Implementation; build and regression tests required", task = "write" },
                        ("weaken", 1) => new { action = "amend", criteria = new[] { new { id = "has_filename", kind = "review", method = "check filename" } }, reason = "Retry with easier checks", report = "Skip build" },
                        ("resume", 1) => new { action = "inspect", report = "Inspect", task = "inspect" },
                        ("weak", 2) or ("merge", 3) => new { action = "review", report = "Review", task = "weak-review" },
                        ("alternatives", 1) => new { criteria = new[] { new { id = "files", kind = "review", method = "Confirm a.txt alone exists" } }, action = "parallel", report = "Competing candidates", tasks = new[] { "a", "b" }.Select(n => new { title = n, action = "edit", task = "stage-" + n, paths = new[] { n + ".txt" }, optional = true }) },
                        ("alternatives", 2) => new { action = "integrate", report = "Selected a", task = "apply selected", proposalIds = JsonNode.Parse(((string)req["params"]!["prompt"]![0]!["text"]!).Split('\n')[^1])!["staged"]!.AsArray().Where(j => (string?)j!["Title"] == "a").Select(j => (string)j!["Id"]!).ToArray() },
                        ("alternatives", 3) => new { action = "review", report = "Only selected candidate is required", task = "verify-a" },
                        ("merge", 1) => new { criteria = new[] { new { id = "files", kind = "review", method = "Verify both files" } }, action = "parallel", report = "Two independent edits", tasks = new[] { "a", "b" }.Select(s => new { title = s, action = "edit", task = "stage-" + s, paths = new[] { s + ".txt" } }) },
                        ("merge", 2) => new { action = "integrate", report = "Integrate", task = "claim-applied" },
                        _ => new { action = "finish", report = "Done" }
                    };
                    Emit(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId = "coordinator", update = new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text = JsonSerializer.Serialize(decision) } } } });
                    result = new { stopReason = "end_turn" };
                }
                Emit(new { jsonrpc = "2.0", id = (int)req["id"]!, result });
            }
            return;
        }
        var previousMode = mode;
        var oldNeon = Environment.GetEnvironmentVariable("NEON_WORKBENCH_AGY");
        var oldWorker = Environment.GetEnvironmentVariable("NEON_WORKBENCH_CODEX");
        var root = Directory.CreateTempSubdirectory("orche-review-check-").FullName;
        Environment.SetEnvironmentVariable("NEON_WORKBENCH_AGY", Environment.ProcessPath);
        Environment.SetEnvironmentVariable("NEON_WORKBENCH_CODEX", Environment.ProcessPath);
        async Task<Conversation> Run(string dir, string scenario, string prompt)
        {
            Environment.SetEnvironmentVariable("ORCHE_REVIEW_CASE", scenario);
            using var db = new ConversationStore(Path.Combine(root, dir + "-state"));
            string project = Directory.CreateDirectory(Path.Combine(root, dir)).FullName;
            using var unrelated=new FileStream(Path.Combine(project,"unrelated.pak"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            if(scenario is "root-check" or "root-change")
            {
                File.WriteAllText(Path.Combine(project,"fixture.csproj"),"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
                File.WriteAllText(Path.Combine(project,"Dependency.cs"),"class Dependency {}");
                File.WriteAllText(Path.Combine(project,"NuGet.Config"),"""<configuration><packageSources><clear /></packageSources></configuration>""");
            }
            if (scenario is "build-check" or "tampered-check") File.WriteAllText(Path.Combine(project, "verify.cmd"), "@echo off\r\nmkdir bin\r\ncopy /y code.txt bin\\compiled.txt >nul\r\nexit /b %errorlevel%\r\n");
            var chat = db.Load().SingleOrDefault() ?? new Conversation { Project = project };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            bool invalidated=false;
            void Save(Conversation updated)
            {
                db.Save(updated);
                if(scenario=="root-change" && !invalidated && updated.Messages.LastOrDefault()?.IsReviewReport==true)
                {
                    File.WriteAllText(Path.Combine(project,"Dependency.cs"),"broken after review");
                    invalidated=true;
                }
            }
            await new WorkbenchRunner().Run(chat, prompt, [], true, db.DirectoryPath, Save, timeout.Token);
            return db.Load().Single();
        }
        try
        {
            foreach (int assignments in new[] { 19, 24 })
            {
                string dir = "previous-limit-" + assignments;
                var open = new RunLedger { Goal = "Edit and verify", Writes = 8, Assignments = assignments, NeedsReview = true,
                    Criteria = [new("compile", "command", "cmd.exe /d /c verify.cmd")] };
                using (var old = new ConversationStore(Path.Combine(root, dir + "-state")))
                    old.Save(new Conversation { Project = Path.Combine(root, dir), Status = "미해결", Messages = [
                        new("나", "요청", open.Goal) { Run = open, RunId = open.Id },
                        new("실행기", "반복 한도", "이 실행의 위임 또는 수정 한도에 도달했습니다.") ] });

                var continued = await Run(dir, "build-check", "같은 대화에서 수정하고 검증해 줘.");
                var run = continued.Messages.Select(m => m.Run).OfType<RunLedger>().Single();
                Assert(continued.Status == "완료" && run.Closed && run.Id == open.Id &&
                    run.Writes == 9 && run.Assignments == assignments + 2 &&
                    File.ReadAllText(Path.Combine(continued.Project, "code.txt")) == "changed" &&
                    run.Evidence.Single().Command?.ExitCode == 0,
                    $"Could not resume the saved ledger at 8 edits and {assignments} assignments: " + continued.Messages.Last().Text);
                Console.WriteLine($"PASS persisted ledger resumes at 8 edits / {assignments} assignments and closes after independent verification");
            }
            foreach (var scenario in new[] { "build-check", "tampered-check", "root-check", "root-change" })
            {
                var build = await Run(scenario, scenario, "Write the change and verify it with verify.cmd.");
                var proof = build.Messages.Select(m => m.Run).First(l => l != null)!.Evidence.Single();
                Assert((build.Status == "완료") == (scenario is "build-check" or "root-check") && proof.Command?.ExitCode == 0 && !Directory.Exists(Path.Combine(build.Project, "bin")) && !Directory.Exists(Path.Combine(build.Project,"obj")) &&
                    File.ReadAllText(Path.Combine(build.Project, "code.txt")) == "changed", "isolated command validation failed: " + build.Messages.Last().Text);
                Console.WriteLine("PASS independent verification " + scenario);
            }
            var weak = await Run("weak", "weak", "Implement the change. Both a passing build and passing regression tests are required.");
            Assert(weak.Status != "완료", "Missing required checks allowed completion");
            Console.WriteLine("PASS missing required evidence blocks completion");
            var first = await Run("resume", "disconnect", "Edit and independently verify.");
            Assert(first.Status == "실패" && File.ReadAllText(Path.Combine(root, "resume", "code.txt")) == "changed", "Disconnect case incomplete");
            var resume = await Run("resume", "resume", "이어서 작업하고 마무리해 줘.");
            Assert(resume.Status != "완료" && !resume.Messages.Any(m => m.IsReviewReport), "A restart cleared review obligations");
            Console.WriteLine("PASS interrupted edit retains review obligations");
            var weakened = await Run("resume", "weaken", "이어서 마무리해 줘.");
            Assert(weakened.Status != "완료" && !weakened.Messages.Any(m => m.Kind == "기준 변경"), "Resuming weakened required criteria");
            Console.WriteLine("PASS resuming cannot silently weaken a required criterion");
            var merge = await Run("merge", "merge", "Add a.txt and b.txt and verify both files exist.");
            var jobs = merge.Messages.SelectMany(m => m.Workers ?? []).ToList();
            Assert(jobs.Count == 2 && jobs.All(j => j.MergeStatus == "applied" && File.ReadAllText(Path.Combine(merge.Project, j.Title + ".txt")) == "changed") && merge.Status != "완료", "Unapplied files or unverified merge accepted");
            Console.WriteLine("PASS proposal application checked on disk");
            var alternatives = await Run("alternatives", "alternatives", "Compare two proposals and choose one.");
            var candidates = alternatives.Messages.SelectMany(m => m.Workers ?? []).ToArray();
            Assert(alternatives.Status == "완료" && candidates.Any(j => j.Title == "a" && j.MergeStatus == "applied") && candidates.Any(j => j.Title == "b" && j.MergeStatus == "deferred"), "Unselected optional proposal blocked completion: " + alternatives.Messages.Last().Text);
            Console.WriteLine("PASS only selected candidate applied; optional alternative does not block completion");

        }
        finally
        {
            Environment.SetEnvironmentVariable("ORCHE_REVIEW_CASE", previousMode);
            Environment.SetEnvironmentVariable("NEON_WORKBENCH_AGY", oldNeon);
            Environment.SetEnvironmentVariable("NEON_WORKBENCH_CODEX", oldWorker);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }
}
