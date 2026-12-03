using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalWorkbench.Core;

// Each instance owns one local stdio server. Only the reader consumes stdout; requests may be sent while a turn streams.
internal sealed class AstraTurn : IAsyncDisposable
{
    private readonly Process process;
    private readonly Task<string> stderr;
    private readonly Task reader;
    private readonly SemaphoreSlim writing = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode>> pending = new();
    private readonly TaskCompletionSource<WorkerAnswer> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<CommandReceipt> commands = [];
    private readonly Action<string> activity;
    private readonly Action<string, string?> connected;
    private string? threadId, turnId, report;
    private int lastId;
    private volatile bool ended;
    private Exception? readerFailure;

    public AstraTurn(string cwd, Action<string> activity, Action<string, string?> connected)
    {
        this.activity = activity; this.connected = connected;
        process = LocalCli.Start(LocalCli.Find(false), ["app-server", "--listen", "stdio://"], cwd);
        stderr = LocalCli.ErrorTail(process);
        reader = Read();
    }
    public bool Active => !ended && turnId != null;
    public string? TurnId => turnId;
    public string? ThreadId => threadId;
    private async Task Write(object message, CancellationToken ct)
    {
        await writing.WaitAsync(ct);
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
        }
        finally { writing.Release(); }
    }
    private async Task<JsonNode> Request(string method, object args, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref lastId);
        var reply = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = reply;
        try
        {
            if (Volatile.Read(ref readerFailure) is Exception failure) throw new IOException("Codex 연결 종료", failure);
            await Write(new { id, method, @params = args }, ct);
            return await reply.Task.WaitAsync(ct);
        }
        finally { pending.TryRemove(id, out _); }
    }
    private void StartTurn(string id)
    {
        if (ended || Interlocked.CompareExchange(ref turnId, id, null) != null) return;
        connected(threadId!, id); activity("작업자가 요청을 받았습니다");
    }
    private async Task Read()
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is string line)
            {
                var msg = JsonNode.Parse(line)!;
                var method = (string?)msg["method"];
                if (msg["id"] != null)
                {
                    if (method != null)
                    {
                        object? result = method switch
                        {
                            "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" => new { decision = "decline" },
                            "item/permissions/requestApproval" => new { permissions = new { }, scope = "turn" },
                            _ => null
                        };
                        if (result == null) await Write(new { id = msg["id"], error = new { code = -32601, message = "Client method unavailable" } }, default);
                        else await Write(new { id = msg["id"], result }, default);
                        continue;
                    }
                    if (int.TryParse(msg["id"]!.ToString(), out var id) && pending.TryGetValue(id, out var reply))
                    {
                        if (msg["error"] != null) reply.TrySetException(new IOException(msg["error"]!["message"]?.ToString() ?? "Codex 요청 거절"));
                        else reply.TrySetResult(msg["result"] ?? new JsonObject());
                    }
                    continue;
                }
                var p = msg["params"];
                if (p == null || (string?)p["threadId"] != threadId || ended) continue;
                if (method == "turn/started" && (string?)p["turn"]?["id"] is string started) { StartTurn(started); continue; }
                if (method == "turn/completed" && (string?)p["turn"]?["id"] is string completed)
                {
                    if (turnId != null && completed != turnId) continue;
                    ended = true;
                    if ((string?)p["turn"]!["status"] == "completed" && !string.IsNullOrWhiteSpace(report))
                        finished.TrySetResult(new(threadId!, report, [.. commands]));
                    else finished.TrySetException(new IOException(p["turn"]!["error"]?["message"]?.ToString() ?? "워커가 최종 보고 없이 종료됐습니다."));
                    continue;
                }
                if (method is not ("item/started" or "item/completed") || p["item"] is not JsonObject item ||
                    turnId != null && (string?)p["turnId"] != turnId) continue;
                bool done = method == "item/completed";
                switch ((string?)item["type"])
                {
                    case "commandExecution":
                        if (done && (int?)item["exitCode"] is int code && (string?)item["command"] is string command)
                        { commands.Add(new(command, code, (string?)item["cwd"])); activity("명령 종료 · 종료 코드 " + code); }
                        else activity("명령 실행 중");
                        break;
                    case "agentMessage" when done:
                        if ((string?)item["phase"] != "commentary") report = (string?)item["text"];
                        else activity(Compact((string?)item["text"]));
                        break;
                    case "fileChange": activity(done ? "파일 변경 종료" : "파일 변경 중"); break;
                    case "mcpToolCall": activity(done ? "도구 호출 종료" : "도구 호출 중"); break;
                    case "webSearch": activity(done ? "웹 검색 종료" : "웹 검색 중"); break;
                }
            }
            throw new EndOfStreamException("Codex app-server 연결 종료 · " + await stderr);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref readerFailure, ex); ended = true;
            foreach (var r in pending.Values) r.TrySetException(ex);
            finished.TrySetException(ex);
        }
    }
    private static string Compact(string? value)
    {
        var s = (value ?? "진행 중").ReplaceLineEndings(" ");
        return s.Length > 240 ? s[..240] + "…" : s;
    }
    public async Task<WorkerAnswer> Run(string cwd, string brief, bool write, ModelChoice model, Attachment[] files, CancellationToken ct, string? reviewProject=null)
    {
        await Request("initialize", new { clientInfo = new { name = "orche", title = "Orche", version = "0.2" }, capabilities = new { } }, ct);
        await Write(new { method = "initialized" }, ct);
        var thread=new Dictionary<string,object?> { ["cwd"]=cwd, ["model"]=model.Id, ["approvalPolicy"]="never", ["sandbox"]=write ? "workspace-write" : "read-only" };
        if(reviewProject!=null)
        {
            // Keep the sandbox rooted at the private output directory even when a command runs in the real project.
            thread["config"]=new Dictionary<string,object> { ["shell_environment_policy.set"]=new {
                ORCHE_VERIFY_OUTPUT=cwd, ORCHE_VERIFY_PROJECT=reviewProject
            }};
        }
        var opened = await Request("thread/start", thread, ct);
        threadId = (string?)opened["thread"]?["id"] ?? throw new IOException("Codex 세션 ID 누락");
        connected(threadId, null); activity("작업자 세션 연결됨");
        var turn = new Dictionary<string,object?> { ["threadId"]=threadId, ["input"]=await AstraClient.Input(brief, files, ct) };
        if(model.Effort!=null)turn["effort"]=model.Effort.Id;
        var result = await Request("turn/start", turn, ct);
        StartTurn((string?)result["turn"]?["id"] ?? throw new IOException("Codex 턴 ID 누락"));
        try { return await finished.Task.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (Active)
            {
                using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await Request("turn/interrupt", new { threadId, turnId }, bound.Token); } catch (Exception) { }
            }
            throw;
        }
    }
    public async Task<bool> Steer(string expected, string message, Attachment[] files, CancellationToken ct)
    {
        if (!Active || expected != turnId) return false;
        try
        {
            var r = await Request("turn/steer", new { threadId, expectedTurnId = expected, input = await AstraClient.Input(message, files, ct) }, ct);
            return (string?)r["turnId"] == expected;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && (e is IOException or ObjectDisposedException or InvalidOperationException)) { return false; }
    }
    public async ValueTask DisposeAsync()
    {
        LocalCli.Stop(process); await reader; process.Dispose();
    }
}
