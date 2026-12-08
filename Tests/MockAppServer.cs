using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class MockAppServer
{
    public static async Task Serve()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        string thread = Guid.NewGuid().ToString("N"), turn = Guid.NewGuid().ToString("N");
        string? assignedModel=null;
        string? reviewProject=null,reviewOutput=null;
        void Emit(object obj) => Console.WriteLine(JsonSerializer.Serialize(obj));
        void Event(string method, object data) => Emit(new { method, @params = data });
        void Item(string method, object item) => Event(method, new { threadId = thread, turnId = turn, item });
        var steer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var permission=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var repeatedPermission=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Work(JsonArray input)
        {
            try
            {
                Event("turn/started", new { threadId = thread, turn = new { id = turn, status = "inProgress" } });
                string prompt = (string)input[0]!["text"]!;
                string? mode = Environment.GetEnvironmentVariable("ORCHE_STEER_TEST");
                string answer = "";
                if(prompt.StartsWith("fixture-patch-"))
                {
                    const string itemId="exec-patch";
                    var item=new {type="fileChange",id=itemId,changes=new[]{
                        new {path="A.cs",kind=new {type="update"},diff="@@ -1 +1 @@\n-old\n+new"},
                        new {path="B.cs",kind=new {type="delete"},diff="-old"}
                    }};
                    if(prompt=="fixture-patch-updated")
                    {
                        Item("item/started",new {type="fileChange",id=itemId,changes=Array.Empty<object>()});
                        Event("item/fileChange/patchUpdated",new {threadId=thread,turnId=turn,itemId,changes=item.changes});
                    }
                    else Item("item/started",item);
                    if(prompt=="fixture-patch-completed")Item("item/completed",item);
                    Emit(new {id="approve",method="item/fileChange/requestApproval",@params=new {
                        threadId=prompt=="fixture-patch-wrong-thread"?"other":thread,turnId=prompt=="fixture-patch-wrong-turn"?"other":turn,
                        itemId=prompt=="fixture-patch-wrong-item"?"other":itemId,reason="command failed; retry without sandbox?"}});
                    if(prompt=="fixture-patch-changed-during-review")
                    {
                        Event("item/fileChange/patchUpdated",new {threadId=thread,turnId=turn,itemId,changes=new[]{
                            new {path="out-of-scope.cs",kind=new {type="delete"},diff="-removed"}}});
                        Item("item/completed",new {type="agentMessage",phase="commentary",text="patch changed"});
                    }
                    answer=await permission.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                else if(prompt.StartsWith("fixture-approval-"))
                {
                    Emit(new {id="approve",method="item/commandExecution/requestApproval",@params=new {threadId=thread,turnId=turn,command=Environment.GetEnvironmentVariable("ORCHE_COMBINED_P4")=="1" ? $"p4 -p example:1666 -u tester -c project where Assets/{thread}.cs" : prompt.StartsWith("fixture-approval-different")?"git diff":"git status"}});
                    var approvalTimeout=Environment.GetEnvironmentVariable("ORCHE_TEST_PM_ASK")=="1"?45:10;
                    answer=await permission.Task.WaitAsync(TimeSpan.FromSeconds(approvalTimeout));
                    if(prompt.StartsWith("fixture-approval-allow") && answer=="accept" && Environment.GetEnvironmentVariable("ORCHE_TEST_STATE") is {} receiptDirectory)
                        File.WriteAllText(Path.Combine(receiptDirectory,thread+".approval-receipt"),answer);
                    if(prompt.StartsWith("fixture-approval-deny"))
                    {
                        answer+=" "+await steer.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        if(Environment.GetEnvironmentVariable("ORCHE_TEST_STATE") is {} root && File.Exists(Path.Combine(root,"prefer-alternative")))
                        {
                            if(!answer.StartsWith("decline") || !answer.Contains("USE_LOCAL_OUTPUT"))throw new Exception("PM did not decline and steer");
                            Emit(new {id="approve-again",method="item/commandExecution/requestApproval",@params=new {threadId=thread,turnId=turn,command="git status"}});
                            if(await repeatedPermission.Task.WaitAsync(TimeSpan.FromSeconds(25))!="decline")throw new Exception("Repeated redirect was approved");
                        }
                    }
                }
                else if(Path.GetFileName(Path.GetDirectoryName(Environment.CurrentDirectory))=="coordinator")
                {
                    if(assignedModel!="gpt-6.2-sol")throw new Exception("Wrong leader model");
                    answer=prompt.Contains("remember-blue")?"Codex received handoff":"Codex resumed";
                }
                else if (mode != null)
                {
                    string root = Environment.GetEnvironmentVariable("ORCHE_TEST_STATE")!;
                    string job = prompt.Split('\n')[0].Trim();
                    if(job=="hold-original")
                    {
                        while(!File.Exists(Path.Combine(root,"release")))await Task.Delay(15);
                        answer="original done";
                    }
                    else if(job=="check-goal") answer="독립 검토 결과";
                    else if (job == "primary")
                    {
                        File.WriteAllText(Path.Combine(root, "ready"), "ok");
                        Item("item/started", new { type = "commandExecution" });
                        if (mode == "stale")
                        {
                            while (!File.Exists(Path.Combine(root, "release"))) await Task.Delay(15);
                            answer = "CACHE_KEY";
                        }
                        else answer = await steer.Task.WaitAsync(TimeSpan.FromSeconds(30));
                        if (!answer.Contains("CACHE_KEY")) throw new Exception("missing scout finding");
                        if ((mode is "user" or "replace") && (!answer.Contains("BLUE") || !answer.Contains("ATTACHED-VALUE"))) throw new Exception("missing user input");
                        File.WriteAllText("result.txt", answer);
                    }
                    else if (job == "scout")
                    {
                        while (!File.Exists(Path.Combine(root, "ready"))) await Task.Delay(25);
                        answer = "The actual cause is CACHE_KEY.";
                    }
                    else if (job == "late-edit")
                    {
                        while (!File.Exists(Path.Combine(root, "release"))) await Task.Delay(15);
                        File.WriteAllText("result.txt", "obsolete"); answer = "Old draft finished.";
                    }
                    else if (job == "verify" && (mode is "user" or "replace") && !input.ToJsonString().Contains("ATTACHED-VALUE"))
                        throw new Exception("new worker did not get user's attachment");
                    else if (job == "verify") answer = File.ReadAllText("result.txt").Contains("CACHE_KEY") ?
                        """{"report":"verified","checks":[{"criterion":"cache","status":"pass","evidence":"read final file"}]}""" : throw new Exception("no finding in file");
                    else throw new Exception(job);
                }
                else if(prompt.StartsWith("ORCHE_STANDALONE_CHECK\n",StringComparison.Ordinal))
                {
                    var check=JsonNode.Parse(prompt.Split('\n')[^1])!;
                    if(reviewOutput==null || (string?)check["workdir"]!=reviewProject || (string?)check["method"]!=CompletionCases.UnityBuild)
                        throw new Exception("incorrect standalone build request");
                    var start=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,WorkingDirectory=reviewProject!,RedirectStandardOutput=true,CreateNoWindow=true};
                    foreach(var arg in new[]{"-NoProfile","-NonInteractive","-Command",CompletionCases.UnityBuild})start.ArgumentList.Add(arg);
                    start.Environment["ORCHE_VERIFY_OUTPUT"]=reviewOutput;
                    using var shell=Process.Start(start)!;
                    await shell.StandardOutput.ReadToEndAsync();await shell.WaitForExitAsync();
                    Item("item/completed",new{type="commandExecution",cwd=reviewProject,command="powershell -Command "+CompletionCases.UnityBuild,exitCode=shell.ExitCode});
                    answer="standalone check completed";
                }
                else if (prompt.StartsWith("receipt-review", StringComparison.Ordinal))
                {
                    string cwd = new Uri(reviewProject ?? Environment.CurrentDirectory).AbsoluteUri;
                    void Complete(object command, object? exitCode, object directory) =>
                        Item("item/completed", new { type = "commandExecution", command, exitCode, cwd = directory });
                    foreach (object invalid in new object[] { new { bad = true }, new[] { "invalid" } })
                    {
                        Item("item/completed", new { type = invalid });
                        Item("item/completed", new { type = "agentMessage", phase = invalid, text = "invalid phase" });
                        Item("item/completed", new { type = "agentMessage", phase = "final_answer", text = invalid });
                        Item("item/completed", new { type = "agentMessage", phase = "commentary", text = invalid });
                        Complete("git", invalid, cwd);
                    }
                    Complete(new[] { "git" }, 0, cwd);
                    Complete(new { bad = true }, 0, cwd);
                    Complete("git", "0", cwd);
                    Item("item/completed", new { type = "commandExecution", command = "git", cwd });
                    Complete("git", 0, new { bad = true });
                    foreach (var (method, rust) in new[] { (CompletionCases.BuildWinui, true), (CompletionCases.TestCore, false) })
                    {
                        string payload = Environment.GetEnvironmentVariable("ORCHE_REVIEW_CASE") == "receipt-mismatch" ? "other" : method;
                        Complete("pwsh.exe -NoProfile -Command " + CompletionCases.ShellQuote(payload, rust), 0, cwd);
                    }
                    answer = """{"report":"checked both","checks":[{"criterion":"build-winui","status":"pass","evidence":"raw build"},{"criterion":"test-core","status":"pass","evidence":"raw tests"}]}""";
                }
                else
                {
                    var info = new ProcessStartInfo(Environment.ProcessPath!, "exec")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        StandardInputEncoding = new UTF8Encoding(false),
                        StandardOutputEncoding = Encoding.UTF8
                    };
                    if(reviewProject!=null)
                    {
                        if(!prompt.Contains(reviewProject) || reviewOutput!=Environment.CurrentDirectory || reviewProject==reviewOutput)
                            throw new InvalidOperationException("Verification sandbox or command directory mismatch");
                        info.WorkingDirectory=reviewProject;
                        info.Environment["ORCHE_VERIFY_OUTPUT"]=reviewOutput;
                    }
                    using var child = Process.Start(info)!;
                    await child.StandardInput.WriteAsync(prompt); child.StandardInput.Close();
                    while (await child.StandardOutput.ReadLineAsync() is string line)
                    {
                        var e = JsonNode.Parse(line)!;
                        if ((string?)e["type"] == "turn.failed") throw new Exception((string?)e["error"]!["message"]);
                        if (e["item"] is not JsonObject i) continue;
                        switch ((string?)i["type"])
                        {
                            case "agent_message": answer = (string)i["text"]!; break;
                            case "command_execution":
                                if (i["exit_code"] != null) Item("item/completed", new { type = "commandExecution", command = (string?)i["command"], exitCode = (int?)i["exit_code"], cwd = info.WorkingDirectory.Length==0 ? Environment.CurrentDirectory : info.WorkingDirectory });
                                else Item("item/started", new { type = "commandExecution" });
                                break;
                        }
                    }
                    await child.WaitForExitAsync();
                    if (child.ExitCode != 0) throw new Exception("Fixture worker exited " + child.ExitCode);
                }
                Item("item/completed", new { type = "agentMessage", phase = "final_answer", text = answer });
                Event("turn/completed", new { threadId = thread, turn = new { id = turn, status = "completed" } });
                if (mode == "stale" && prompt.StartsWith("primary")) File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("ORCHE_TEST_STATE")!, "ended"), "ok");
            }
            catch (Exception ex) { Event("turn/completed", new { threadId = thread, turn = new { id = turn, status = "failed", error = new { message = ex.Message } } }); }
        }
        while (await Console.In.ReadLineAsync() is string line)
        {
            var r = JsonNode.Parse(line)!;
            if (r["id"] == null) continue;
            if(r["id"]!.ToString()=="approve-again"){repeatedPermission.TrySetResult(r["result"]?["decision"]?.ToString()??"");continue;}
            if(r["id"]!.ToString()=="approve"){permission.TrySetResult(r["result"]?["decision"]?.ToString()??"");continue;}
            int id = (int)r["id"]!;
            void Result(object data) => Emit(new { id, result = data });
            switch ((string?)r["method"])
            {
                case "initialize": Result(new { userAgent = "test" }); break;
                case "model/list" when Environment.GetEnvironmentVariable("ORCHE_TEST_SCENARIO")=="model-route":
                    Result(new {data=new[]{"gpt-6.2-astra","gpt-6.2-sol"}.Select(model=>new {model,
                        supportedReasoningEfforts=RoutingCases.Levels().Select(reasoningEffort=>new {reasoningEffort})})});
                    break;
                case "model/list":
                    Result(new {data=new[]{new {model="gpt-6.2-astra", displayName="GPT-6.2 Astra",
                        supportedReasoningEfforts=RoutingCases.Levels().Select(reasoningEffort=>new {reasoningEffort})}}});
                    break;
                case "thread/resume":
                    thread=(string)r["params"]!["threadId"]!;goto case "thread/start";
                case "thread/start":
                    assignedModel=(string?)r["params"]?["model"];
                    if(r["params"]?["config"]?["shell_environment_policy.set"] is JsonObject env)
                    {
                        reviewProject=(string?)env["ORCHE_VERIFY_PROJECT"];
                        reviewOutput=(string?)env["ORCHE_VERIFY_OUTPUT"];
                        if((string?)r["params"]?["sandbox"]!="workspace-write" || (string?)r["params"]?["cwd"]!=reviewOutput)
                            throw new InvalidOperationException("Original project must stay outside the writable workspace");
                    }
                    Result(new { thread = new { id = thread } }); break;
                case "turn/start":
                    var parameters=r["params"]!.AsObject();
                    RoutingCases.AssertTurn(parameters);
                    if(Environment.GetEnvironmentVariable("ORCHE_TEST_SCENARIO")=="model-route" &&
                       assignedModel!=(((string)parameters["input"]![0]!["text"]!).Split('\n')[0]=="alpha"?"gpt-6.2-sol":"gpt-6.2-astra"))
                        throw new InvalidOperationException("Unexpected model on worker thread");
                    Result(new { turn = new { id = turn, status = "inProgress" } });
                    _ = Work(r["params"]!["input"]!.AsArray()); break;
                case "turn/steer":
                    if ((string?)r["params"]!["expectedTurnId"] != turn || (string?)r["params"]!["threadId"] != thread)
                        Emit(new { id, error = new { message = "stale turn" } });
                    else { Result(new { turnId = turn }); steer.TrySetResult(string.Join("\n", r["params"]!["input"]!.AsArray().Select(v => (string?)v!["text"]))); }
                    break;
                case "turn/interrupt": Result(new { }); steer.TrySetCanceled(); break;
            }
        }
    }
}
