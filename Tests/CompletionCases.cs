using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class CompletionCases
{
    private const string ProjectBuild = "cmd.exe /d /c dotnet build fixture.csproj --artifacts-path \"%ORCHE_VERIFY_OUTPUT%\" --nologo -v:q";
    internal const string UnityBuild = """$verifyRoot = [IO.Path]::GetFullPath($env:ORCHE_VERIFY_OUTPUT); dotnet msbuild ./Assembly-CSharp.csproj -nologo -t:Build -m:1 "-p:OutputPath=$verifyRoot/bin/" """;
    internal const string BuildWinui = "dotnet build .\\LocalWorkbench.csproj -c Debug --artifacts-path \"$env:ORCHE_VERIFY_OUTPUT\"";
    internal const string TestCore = """& (Join-Path $env:ORCHE_VERIFY_OUTPUT 'bin\Workbench.Tests\debug\Workbench.Tests.exe')""";

    internal static string ShellQuote(string value, bool rust) =>
        "'" + value.Replace("'", rust ? "'\"'\"'" : "'\\''") + "'";

    private static void VerifyReceipts()
    {
        const string project = @"C:\한 글";
        VerifiedCriterion Record(string expected, List<CommandReceipt> receipts, string directory = project, string status = "pass")
        {
            var ledger = new RunLedger { Criteria = [new("check", "command", expected)] };
            ledger.Record(new("session", "", receipts), [new("check", status, "review")], "state", directory);
            return ledger.Evidence.Single();
        }
        void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("Receipt case: " + name);
        }
        foreach (var dir in new (string? actual, string expected, bool matches)[] {
            (project, project, true), (@"c:\한 글\", project, true), (@"C:\", @"C:\", true),
            ("file:///C:/%ED%95%9C%20%EA%B8%80", project, true), ("file://localhost/C:/한%20글", project, true),
            (@"C:\dir\a#1", @"C:\dir\a#1", true), (@"C:\dir\a%20b", @"C:\dir\a%20b", true),
            (@"C:\a%20b", @"C:\a b", false), (null, project, false), ("  ", project, false),
            ("relative", project, false), (@"C:\other", project, false), ("https://example.org/", project, false),
            ("file:///C:/x?", @"C:\x", false), ("file:///C:/x#", @"C:\x", false),
            ("file:///C:/x?q", @"C:\x", false), ("file:///C:/x#f", @"C:\x", false),
            ("file:///foo/bar", project, false), ("C:\\bad\0", project, false) })
            Check((Record("git", [new("git", 0, dir.actual)], dir.expected).Command != null) == dir.matches, dir.actual ?? "null");

        string registered=UnityBuild.Trim();
        string wrapped="if ($env:ORCHE_VERIFY_OUTPUT -ne 'expected') {throw 'output mismatch'}\n& {\n"+registered+
            "\n$script:buildExit=$LASTEXITCODE\n} | Out-String\nGet-FileHash ./Assembly-CSharp.csproj\nexit $buildExit";
        foreach(bool rust in new[]{false,true})
        {
            string invocation="powershell.exe -Command "+ShellQuote(wrapped,rust);
            Check(RunLedger.ContainsCommandStep(invocation,registered),"recognize wrapped Unity build for separate execution");
            Check(Record(registered,[new(invocation,0,project)]).Status=="unverified","wrapper exit cannot establish Unity build success");
        }
        const string flags = "-NoProfile -NOLOGO -NonInteractive -Command ";
        foreach (string method in new[] { BuildWinui.Trim(), TestCore, "echo '", @"echo C:\tail\" })
        {
            string windows = "\"" + System.Text.RegularExpressions.Regex.Replace(method, """(\\*)("|$)""",
                m => new string('\\', 2 * m.Groups[1].Length) + (m.Groups[2].Value == "\"" ? "\\\"" : "")) + "\"";
            foreach (string payload in new[] { method, "\"" + method + "\"", windows,
                "\"" + method.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
                ShellQuote(method, true), ShellQuote(method, false), ShellQuote(method, false) + "''" })
            foreach (string exe in new[] { "pwsh", "\"C:\\Program Files\\pwsh.exe\"", "'C:\\Program Files\\PowerShell.exe'" })
                Check(Record(method, [new(exe + " " + flags + payload, 0, project)]).Status == "pass", payload);
        }
        const string propsCommand = """dotnet test fixture.csproj --filter "A|B" -p:DirectoryBuildPropsPath="$env:ORCHE_VERIFY_OUTPUT\verify.props" """ ;
        const string mixedPayload = """'dotnet test fixture.csproj --filter "A|B" -p:DirectoryBuildPropsPath="$env:ORCHE_VERIFY_OUTPUT'"\\verify.props\"" """;
        Check(Record(propsCommand.Trim(), [new("powershell.exe -Command "+mixedPayload.Trim(),0,project)]).Status=="pass","Codex mixed quoting");
        Check(Record(propsCommand.Replace("A|B","A").Trim(), [new("powershell.exe -Command "+mixedPayload.Trim(),0,project)]).Status=="unverified","different filter");
        Check(Record(propsCommand.Trim(), [new("powershell.exe -Command "+mixedPayload.Trim()+"; exit 0",0,project)]).Status=="unverified","trailing exit");
        foreach (int slashes in new[] { 1, 2 })
        {
            string actual = "pwsh -Command \"Write-Out" + new string('\\', slashes) + "\nput ok\"";
            var receipt = new CommandReceipt(actual, 0, project);
            Check(Record("Write-Output ok", [receipt]).Status == (slashes == 1 ? "pass" : "unverified"), actual);
            if (slashes == 2) Check(Record("Write-Out\\\nput ok", [receipt]).Status == "pass", actual);
        }
        const string escaped = "pwsh -Command \"echo \\$env:ORCHE_VERIFY_OUTPUT \\`n\"";
        const string expected = "echo $env:ORCHE_VERIFY_OUTPUT `n";
        Check(Record(expected, [new(escaped, 0, project)]).Status == "pass", escaped);
        Check(Record(expected, [new(escaped + " && whoami", 0, project)]).Status == "unverified", "trailing command");
        foreach (string actual in new[] { "powershell -File git", "pwsh -EncodedCommand git", "pwsh -Unknown -Command git",
            "pwsh -ExecutionPolicy Bypass -Command git", "pwsh -WorkingDirectory x -Command git", "pwsh -Command",
            "cmd.exe /c powershell.exe -Command git", "bash -Command git", "powershell.bat -Command git",
            "powershell.ps1 -Command git", "pwsh -Command 'git' && whoami", "pwsh -Command \"git\"; whoami",
            "pwsh -Command \"git\" && \"whoami\"", "pwsh -Command git status", "pwsh -Command 'git", "pwsh -Command \"git" })
            Check(Record("git", [new(actual, 0, project)]).Status == "unverified", actual);
        Check(Record("git", []).Evidence == "지정한 명령의 종료 기록 없음 (비교 가능한 명령 기록 0건)", "empty summary");
        List<CommandReceipt> split = [new("dotnet", 0, project), new("git", 0, @"C:\Users\SecretUser"),
            new("FAKE_SECRET\npassword", 0, "relative"), new("node FAKE_SECRET", 0, null)];
        var missed = Record("git", split);
        Check(missed is { Status: "unverified", Command: null } && missed.Evidence.Length <= 240 &&
            missed.Evidence == "지정한 명령의 종료 기록 없음 (총 4건 · git/다른 폴더/명령 일치, 기타/폴더 해석 불가/명령 불일치, node/폴더 누락/명령 불일치)", "sanitized summary");
        Check(Record("git", [new("git", 0, project), new("git", 7, project), new("git", 0, null)]) is
            { Status: "fail", Command.ExitCode: 7 }, "last matching receipt");
        foreach (string status in new[] { "unverified", "fail" })
            Check(Record("git", [new("git", 0, project)], status: status).Status == "pass", status);
    }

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
            else if(spec=="compound-unity")
            {
                string copied=Path.Combine(Environment.GetEnvironmentVariable("ORCHE_VERIFY_OUTPUT")!,"ProjectSettings","ProjectVersion.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(copied)!);
                File.Copy(Path.Combine("ProjectSettings","ProjectVersion.txt"),copied);
                Emit(new{type="item.completed",item=new{type="command_execution",command="powershell -Command Get-FileHash code.txt; "+UnityBuild+"; Get-FileHash code.txt",exit_code=0}});
                result="""{"report":"worker build report","checks":[{"criterion":"compile","status":"pass","evidence":"wrapped build"}]}""";
            }
            else if (spec is "build-check" or "root-check" or "publish-only")
            {
                string argsForCheck = spec=="root-check" ? ProjectBuild["cmd.exe ".Length..] : "/d /c verify.cmd";
                if(spec=="publish-only" && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ORCHE_VERIFY_OUTPUT")))throw new Exception("missing standalone publish output root");
                if(spec=="publish-only")argsForCheck="""/d /c dotnet publish fixture.csproj --artifacts-path "%ORCHE_VERIFY_OUTPUT%/build" -o "%ORCHE_VERIFY_OUTPUT%/publish" --nologo -v:q""";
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
                    if (((string?)req["params"]!["prompt"]![0]!["text"])?.StartsWith("ORCHE_CRITERIA_CHANGE") == true)
                    {
                        foreach (var (kind, text) in new[] { ("agent_thought_chunk", "PRIVATE_THOUGHT"), ("agent_message_chunk", """{"quote":"PRIVATE_QUOTE","report":"PRIVATE_REPORT"}""") })
                            Emit(new { method = "session/update", @params = new { sessionId = "coordinator", update = new { sessionUpdate = kind, content = new { type = "text", text } } } });
                        Emit(new { id = (int)req["id"]!, result = new { stopReason = "end_turn" } });
                        continue;
                    }
                    ++turn;
                    if (mode == "receipt-mismatch" && turn == 3 || mode == "receipt-revision" && turn == 4)
                    {
                        var progress = ((string)req["params"]!["prompt"]![0]!["text"]!).Split('\n')
                            .Where(line => line.StartsWith("{\"results\":")).Select(line => JsonNode.Parse(line)!).Single();
                        var checks = progress["results"]![0]!["Checks"]!.AsArray();
                        var evidence = progress["Evidence"]!.AsArray();
                        Assert(checks.Count == 2 && checks.All(c => (string?)c!["Status"] == "unverified"), "raw pass in coordinator prompt");
                        if (mode == "receipt-revision")
                            Assert(evidence.Count == 0 && checks.All(c => ((string)c!["Evidence"]!).Contains("리비전")), "stale coordinator evidence");
                        else
                            Assert(evidence.Count == 2 && checks.All(c => evidence.Any(e => (string?)e!["Id"] == (string?)c!["Criterion"]
                                && (string?)e["Evidence"] == (string?)c["Evidence"] && ((string)c["Evidence"]!).Contains("총 3건"))), "missing coordinator diagnostics");
                    }
                    if (mode == "disconnect" && turn == 2) return;
                    object decision = (mode, turn) switch
                    {
                        ("receipt-ok" or "receipt-mismatch" or "receipt-revision", 1) => new { action = "edit", paths = new[] { "code.txt" }, criteria = new[] {
                            new { id = "build-winui", kind = "command", method = BuildWinui }, new { id = "test-core", kind = "command", method = TestCore } }, report = "edit and verify", task = "write" },
                        ("receipt-ok" or "receipt-mismatch" or "receipt-revision", 2) or ("receipt-revision", 3) =>
                            new { action = "review", report = "verify both", task = "receipt-review" },
                        ("receipt-mismatch", 3) or ("receipt-revision", 4) => new { action = "blocked", report = "Checked coordinator diagnostics" },
                        ("build-check" or "tampered-check", 1) => new { action = "edit", paths = new[] { "code.txt" }, criteria = new[] { new { id = "compile", kind = "command", method = "cmd.exe /d /c verify.cmd" } }, report = "write and check", task = "write" },
                        ("build-check" or "tampered-check", 2) => new { action = "review", paths = new[] { "verify.cmd" }, report = "run verification", task = "build-check" },
                        ("unity-command-ok" or "unity-command-fail",1)=>new {action="edit",paths=new[]{"code.txt"},criteria=new[]{new{id="compile",kind="command",method=UnityBuild}},report="write",task="write"},
                        ("unity-command-ok" or "unity-command-fail",2)=>new {action="review",report="review",task="compound-unity"},
                        ("unity-command-fail",3)=>new {action="blocked",report="build failed"},
                        ("publish-only", 1) => new {action="review",report="실행 파일 게시",task="publish-only"},
                        ("root-check" or "unity-cache" or "root-change", 1) => new { action = "edit", paths = new[] { "code.txt" }, criteria = new[] { new { id = "compile", kind = "command", method = ProjectBuild } }, report = "write and check", task = "write" },
                        ("root-check" or "unity-cache" or "root-change", 2) => new { action = "review", report = "check original project", task = "root-check" },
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
        VerifyReceipts();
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
            if(scenario.StartsWith("unity-command-"))
            {
                string settings=Directory.CreateDirectory(Path.Combine(project,"ProjectSettings")).FullName;
                string version=Path.Combine(settings,"ProjectVersion.txt");
                File.WriteAllText(version,"m_EditorVersion: 2022.3.76f1");
                File.SetAttributes(version,FileAttributes.ReadOnly);
                string task=scenario=="unity-command-ok" ? """<WriteLinesToFile File="$(OutputPath)marker" Lines="built"/>""" : """<Error Text="fixture build failure"/>""";
                File.WriteAllText(Path.Combine(project,"Assembly-CSharp.csproj"),$"""<Project><Target Name="Build"><MakeDir Directories="$(OutputPath)"/>{task}</Target></Project>""");
            }
            if(scenario is "root-check" or "unity-cache" or "root-change" or "publish-only")
            {
                File.WriteAllText(Path.Combine(project,"fixture.csproj"),"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
                File.WriteAllText(Path.Combine(project,"Dependency.cs"),"class Dependency {}");
                File.WriteAllText(Path.Combine(project,"NuGet.Config"),"""<configuration><packageSources><clear /></packageSources></configuration>""");
            }
            if(scenario is "unity-cache" or "root-change")
                foreach(string name in new[]{"Assets","ProjectSettings","Library","Temp"})Directory.CreateDirectory(Path.Combine(project,name));
            if(scenario=="publish-only")
            {
                File.WriteAllText(Path.Combine(project,"fixture.csproj"),"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
                File.WriteAllText(Path.Combine(project,"Program.cs"),"""System.Console.WriteLine("published");""");
            }
            if (scenario is "build-check" or "tampered-check") File.WriteAllText(Path.Combine(project, "verify.cmd"), "@echo off\r\nmkdir bin\r\ncopy /y code.txt bin\\compiled.txt >nul\r\nexit /b %errorlevel%\r\n");
            var chat = db.Load().SingleOrDefault() ?? new Conversation { Project = project };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            bool invalidated=false;
            void Save(Conversation updated)
            {
                db.Save(updated);
                if((scenario is "root-change" or "unity-cache") && !invalidated && updated.Messages.LastOrDefault()?.IsReviewReport==true)
                {
                    if(scenario=="unity-cache")
                        File.WriteAllText(Path.Combine(project,"Library","editor.cache"),"editor updated cache");
                    else File.WriteAllText(Path.Combine(project,"Dependency.cs"),"broken after review");
                    invalidated=true;
                }
            }
            var control = new RunControl();
            void ChangeRevision(RunActivity activity)
            {
                if (!invalidated && chat.Messages.Any(m => m.IsReviewReport) && activity.Detail.Contains("명령 종료"))
                {
                    invalidated = true;
                    control.Post("Recheck this revision.", []);
                }
            }
            var activities = new List<RunActivity>();
            await new WorkbenchRunner().Run(chat, prompt, [], true, db.DirectoryPath, Save, timeout.Token,
                scenario == "receipt-revision" ? ChangeRevision : scenario == "weaken" ? activities.Add : null, control);
            if (scenario == "weaken")
            {
                var judgment = activities.Where(a => a.Stage == "완료 기준 변경 검토").ToArray();
                Assert(judgment.Select(a => a.Detail).SequenceEqual(["응답 수신 중", "응답 처리 중"]) &&
                    judgment.All(a => a.Preview == "" && a.Thought == "") &&
                    !JsonSerializer.Serialize(db.Load()).Contains("PRIVATE_"), "criteria judgment stream isolation");
            }
            return db.Load().Single();
        }
        try
        {
            foreach(var scenario in new[]{"unity-command-ok","unity-command-fail"})
            {
                var chat=await Run(scenario,scenario,"Verify Assembly-CSharp");
                var proof=chat.Messages.Select(m=>m.Run).OfType<RunLedger>().Single().Evidence.Single();
                bool success=scenario=="unity-command-ok";
                Assert(proof.Command is {} receipt && RunLedger.MatchesCommand(receipt.Command,UnityBuild) && (receipt.ExitCode==0)==success && proof.Status==(success?"pass":"fail"),"standalone MSBuild exit code: "+proof.Evidence);
                Assert(chat.Messages.Any(m=>m.IsReviewReport && m.Text=="worker build report") &&
                    chat.Messages.Any(m=>m.Kind=="임시 폴더 정리 경고" && m.Text.Contains("ProjectVersion.txt")) &&
                    (chat.Status=="완료")==success,"cleanup warning must preserve report and verdict");
                Assert(File.GetAttributes(Path.Combine(chat.Project,"ProjectSettings","ProjectVersion.txt")).HasFlag(FileAttributes.ReadOnly),"original readonly attribute lost");
                Console.WriteLine($"PASS {scenario}: standalone MSBuild exit {proof.Command!.ExitCode}, persisted worker report and cleanup warning");
            }
            var published=await Run("publish-only","publish-only","소스 변경 없이 실행 파일을 게시해 줘.");
            string output=Directory.GetFiles(Path.Combine(root,"publish-only-state"),"fixture.exe",SearchOption.AllDirectories)
                .Single(f=>Path.GetFileName(Path.GetDirectoryName(f))=="publish");
            using(var app=Process.Start(new ProcessStartInfo(output){UseShellExecute=false,RedirectStandardOutput=true,CreateNoWindow=true})!)
            {
                Assert((await app.StandardOutput.ReadToEndAsync()).Trim()=="published","published executable did not run");
                await app.WaitForExitAsync();
                Assert(app.ExitCode==0 && published.Status=="완료" && !Directory.Exists(Path.Combine(published.Project,"bin")) &&
                    !Directory.Exists(Path.Combine(published.Project,"obj")),"standalone publish dirtied the source or failed");
            }
            Console.WriteLine("PASS standalone review publishes a retained, runnable executable without source edits");
            await ApprovalContextCases.Run(root);
            foreach(bool allow in new[]{true,false})
            {
                await using var worker=new AstraTurn(root,_=>{},(_,_)=>{});
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var result=await worker.Run(root,"fixture-approval-"+(allow?"allow":"deny"),false,ModelChoice.DefaultWorker,[],timeout.Token,
                    ask:(request,_)=>Task.FromResult(new PermissionAnswer(allow && request.Details.Contains("git status"),allow?null:"로컬 파일로 확인")));
                Assert(allow?result.Report=="accept":result.Report.Contains("decline") && result.Report.Contains("로컬 파일로 확인"),"worker approval decision and denial feedback");
            }
            await using (var turn = new AstraTurn(root, _ => { }, (_, _) => { }))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var result = await turn.Run(root, "receipt-review", false, ModelChoice.DefaultWorker, [], timeout.Token);
                Assert(JsonNode.Parse(result.Report)?["report"]?.GetValue<string>() == "checked both" &&
                    result.Commands.Count == 3 && result.Commands[0] is { Command: "git", Directory: null } &&
                    result.Commands.Skip(1).All(r => r.Directory!.StartsWith("file:///") && r.ExitCode == 0), "malformed completion parsing");
            }
            foreach (string scenario in new[] { "receipt-ok", "receipt-mismatch", "receipt-revision" })
            {
                var chat = await Run(scenario, scenario, "Edit and verify both commands.");
                var ledger = chat.Messages.Select(m => m.Run).OfType<RunLedger>().Single();
                var checks = chat.Messages.Last(m => m.IsReviewReport).Checks!;
                bool pass = scenario == "receipt-ok";
                Assert(checks.Length == 2 && checks.All(c => c.Status == (pass ? "pass" : "unverified")) &&
                    ledger.Closed == pass && (pass || chat.Messages.Any(m => m.Text.Contains("Checked coordinator diagnostics"))), scenario);
                if (scenario == "receipt-revision")
                    Assert(ledger.Evidence.Count == 0 && checks.All(c => c.Evidence.Contains("리비전")) &&
                        chat.Messages.First(m => m.IsReviewReport).Checks!.All(c => c.Status == "pass"), "revision guard");
                else
                    Assert(checks.All(c => ledger.Evidence.Single(e => e.Id == c.Criterion).Evidence == c.Evidence &&
                        (pass || c.Evidence.Contains("지정한 명령의 종료 기록 없음"))), "persisted diagnostics");
                Console.WriteLine("PASS " + scenario);
            }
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
            foreach (var scenario in new[] { "build-check", "tampered-check", "root-check", "unity-cache", "root-change" })
            {
                var build = await Run(scenario, scenario, "Write the change and verify it with verify.cmd.");
                var proof = build.Messages.Select(m => m.Run).First(l => l != null)!.Evidence.Single();
                Assert((build.Status == "완료") == (scenario is "build-check" or "root-check" or "unity-cache") && proof.Command?.ExitCode == 0 && !Directory.Exists(Path.Combine(build.Project, "bin")) && !Directory.Exists(Path.Combine(build.Project,"obj")) &&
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
            foreach(var scenario in new[]{"unity-command-ok","unity-command-fail"})
                foreach(var dir in new[]{scenario,scenario+"-state"})
                    if(Directory.Exists(Path.Combine(root,dir)))
                        foreach(var path in Directory.EnumerateFiles(Path.Combine(root,dir),"ProjectVersion.txt",SearchOption.AllDirectories))
                            File.SetAttributes(path,FileAttributes.Normal);
            Directory.Delete(root, true);
        }
    }
}
