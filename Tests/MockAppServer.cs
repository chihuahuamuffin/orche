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
        string? reviewProject=null,reviewOutput=null;
        void Emit(object obj) => Console.WriteLine(JsonSerializer.Serialize(obj));
        void Event(string method, object data) => Emit(new { method, @params = data });
        void Item(string method, object item) => Event(method, new { threadId = thread, turnId = turn, item });
        var steer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Work(JsonArray input)
        {
            try
            {
                Event("turn/started", new { threadId = thread, turn = new { id = turn, status = "inProgress" } });
                string prompt = (string)input[0]!["text"]!;
                string? mode = Environment.GetEnvironmentVariable("ORCHE_STEER_TEST");
                string answer = "";
                if (mode != null)
                {
                    string root = Environment.GetEnvironmentVariable("ORCHE_TEST_STATE")!;
                    string job = prompt.Split('\n')[0].Trim();
                    if (job == "primary")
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
            int id = (int)r["id"]!;
            void Result(object data) => Emit(new { id, result = data });
            switch ((string?)r["method"])
            {
                case "initialize": Result(new { userAgent = "test" }); break;
                case "model/list":
                    Result(new {data=new[]{new {model="gpt-6.2-astra", displayName="GPT-6.2 Astra",
                        supportedReasoningEfforts=RoutingCases.Levels().Select(reasoningEffort=>new {reasoningEffort})}}});
                    break;
                case "thread/start":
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
