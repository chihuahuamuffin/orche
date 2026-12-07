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
    private readonly ConcurrentDictionary<(string Thread,string Turn,string Item),JsonArray> pendingPatches = new();
    private readonly Action<string> activity;
    private readonly Action<string> commentary;
    private readonly Action<string,bool>? workerAction;
    private readonly Action<string, string?> connected;
    private string? threadId, turnId, report;
    private int lastId;
    private Func<WorkerPermission,CancellationToken,Task<PermissionAnswer>>? ask;
    private string permissionTitle="",permissionDirectory="";
    private bool permissionWrites;
    private CancellationToken runToken;
    private readonly ConcurrentDictionary<string,CancellationTokenSource> approvals=new();
    private volatile bool ended;
    private Exception? readerFailure;

    public AstraTurn(string cwd, Action<string> activity, Action<string, string?> connected, Action<string>? commentary=null,Action<string,bool>? workerAction=null)
    {
        this.workerAction=workerAction;
        this.commentary = commentary ?? activity; this.activity = activity; this.connected = connected;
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
                        if(method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" or "item/permissions/requestApproval")
                            _=AnswerPermission(msg,method);
                        else await Write(new { id = msg["id"], error = new { code = -32601, message = "Client method unavailable" } }, default);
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
                if(method=="serverRequest/resolved" && p?["requestId"]?.ToString() is {} resolved && approvals.TryGetValue(resolved,out var waiting))
                    CancelApproval(waiting);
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
                if (method=="item/fileChange/patchUpdated" && TryGetString(p["threadId"]) is {} updateThread &&
                    TryGetString(p["turnId"]) is {} updateTurn && TryGetString(p["itemId"]) is {} updateItem)
                {
                    var key=(updateThread,updateTurn,updateItem);
                    if(pendingPatches.ContainsKey(key))
                        pendingPatches[key]=p["changes"] as JsonArray ?? new JsonArray();
                    continue;
                }
                if (method is not ("item/started" or "item/completed") || p["item"] is not JsonObject item ||
                    turnId != null && (string?)p["turnId"] != turnId) continue;
                bool done = method == "item/completed";
                string? kind=TryGetString(item["type"]);
                if (TryGetString(p["threadId"]) is {} itemThread && TryGetString(p["turnId"]) is {} itemTurn &&
                    TryGetString(item["id"]) is {Length:>0} itemId)
                {
                    var key=(itemThread,itemTurn,itemId);
                    if (!done && kind=="fileChange")pendingPatches[key]=item["changes"] as JsonArray ?? new JsonArray();
                    else pendingPatches.TryRemove(key,out _);
                }
                if(workerAction!=null && kind is ("commandExecution" or "fileChange" or "mcpToolCall" or "webSearch"))
                {
                    var summary=kind switch{
                        "commandExecution"=>Compact(TryGetString(item["command"]))+" · cwd "+Compact(TryGetString(item["cwd"]))+(done?" · exit "+TryGetInt(item["exitCode"]):""),
                        "fileChange"=>Compact(string.Join(", ",(item["changes"] as JsonArray ?? []).Take(6).Select(f=>TryGetString((f as JsonObject)?["path"])))),
                        "mcpToolCall"=>TryGetString(item["server"])+"/"+TryGetString(item["tool"]),
                        _=>Compact(TryGetString(item["query"]))};
                    workerAction(kind+" "+(done?"종료":"시작")+" · "+summary,done && (kind=="commandExecution" && TryGetInt(item["exitCode"]) is int exit && exit!=0 || TryGetString(item["status"])=="failed"));
                }
                switch (kind)
                {
                    case "commandExecution":
                        if (!done) activity("명령 실행 중");
                        else if (TryGetInt(item["exitCode"]) is int code
                            && TryGetString(item["command"]) is string command && !string.IsNullOrWhiteSpace(command))
                        {
                            commands.Add(new(command, code, TryGetString(item["cwd"])));
                            activity("명령 종료 · 종료 코드 " + code);
                        }
                        break;
                    case "agentMessage" when done:
                        var phase = TryGetString(item["phase"]);
                        if ((item["phase"] != null && phase == null) || TryGetString(item["text"]) is not string text) break;
                        if (phase == "commentary") commentary(Compact(text));
                        else report = text;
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
            foreach(var pendingApproval in approvals.Values)CancelApproval(pendingApproval);
            Volatile.Write(ref readerFailure, ex); ended = true;
            foreach (var r in pending.Values) r.TrySetException(ex);
            finished.TrySetException(ex);
        }
    }
    private static void CancelApproval(CancellationTokenSource waiting)
    {
        try{waiting.Cancel();}catch(ObjectDisposedException){} // Resolution and a local response may arrive together.
    }
    private async Task AnswerPermission(JsonNode msg,string method)
    {
        string id=msg["id"]!.ToString();
        var p=msg["params"]!;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(runToken);
        approvals[id]=stop;
        try
        {
            bool permissions=method=="item/permissions/requestApproval";
            bool edit=method=="item/fileChange/requestApproval";
            (string Thread,string Turn,string Item) patchKey=default;
            JsonArray? approvalChanges=null;
            if (edit && p is JsonObject details && !details.ContainsKey("changes") &&
                TryGetString(p["threadId"]) is {} patchThread && TryGetString(p["turnId"]) is {} patchTurn &&
                TryGetString(p["itemId"]) is {} patchItem && pendingPatches.TryGetValue((patchThread,patchTurn,patchItem),out var changes))
            {
                patchKey=(patchThread,patchTurn,patchItem);
                approvalChanges=changes;
                p=details.DeepClone();
                p["changes"]=changes.DeepClone();
            }
            var fs=p["permissions"]?["fileSystem"] ?? p["additionalPermissions"]?["fileSystem"];
            bool writeRequest=edit || fs?["write"] is JsonArray {Count:>0} ||
                (fs?["entries"] is JsonArray entries && entries.Any(entry=>TryGetString(entry?["access"])=="write"));
            var request=new WorkerPermission(permissionTitle,permissions?"추가 권한":edit?"파일 변경":"명령 실행",
                (string?)p["cwd"]??permissionDirectory,p.ToJsonString(new System.Text.Json.JsonSerializerOptions{
                    WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}),
                permissions?"현재 턴":p["grantRoot"]!=null?"요청된 경로 · 세션":"이번 요청");
            if(writeRequest && !permissionWrites)workerAction?.Invoke("읽기 전용 워커 쓰기 요청 거절 · "+request.Kind,true);
            var answer=ask!=null && (!writeRequest || permissionWrites) && !ended && threadId!=null && (string?)p["threadId"]==threadId
                && turnId!=null && (string?)p["turnId"]==turnId
                ? await ask(request,stop.Token):new PermissionAnswer(false);
            if(answer.Approved && approvalChanges!=null && (!pendingPatches.TryGetValue(patchKey,out var latest) ||
                !JsonNode.DeepEquals(approvalChanges,latest)))
            {
                const string changedPatch="승인 검토 중 패치가 변경되거나 종료되어 수락하지 않았습니다. 현재 변경 목록으로 다시 요청하세요.";
                workerAction?.Invoke(changedPatch,true);
                answer=new PermissionAnswer(false,changedPatch);
            }
            object result=permissions?new { permissions=answer.Approved?p["permissions"]:new JsonObject(),scope="turn" }
                :new {decision=answer.Approved?"accept":"decline"};
            await Write(new {id=msg["id"],result},stop.Token);
            if(!answer.Approved && !string.IsNullOrWhiteSpace(answer.Feedback) && (string?)p["turnId"] is string turn)
                await Steer(turn,"권한 요청이 거절되었습니다. 후속 지시: "+answer.Feedback,[],stop.Token);
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        catch(Exception ex){finished.TrySetException(ex);}
        finally{approvals.TryRemove(id,out _);}
    }
    private static string Compact(string? value)
    {
        var s = (value ?? "진행 중").ReplaceLineEndings(" ");
        return s.Length > 240 ? s[..240] + "…" : s;
    }
    private static int? TryGetInt(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
    private static string? TryGetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public async Task<WorkerAnswer> Run(string cwd, string brief, bool write, ModelChoice model, Attachment[] files, CancellationToken ct, string? reviewProject=null, string? resumeThread=null, Func<WorkerPermission,CancellationToken,Task<PermissionAnswer>>? ask=null,string? workerTitle=null,bool canApproveWrites=false)
    {
        this.ask=ask;permissionTitle=workerTitle??model.Name;permissionDirectory=cwd;permissionWrites=canApproveWrites;runToken=ct;
        await Request("initialize", new { clientInfo = new { name = "orche", title = "Orche", version = "0.2" }, capabilities = new { } }, ct);
        await Write(new { method = "initialized" }, ct);
        var thread=new Dictionary<string,object?> { ["cwd"]=cwd, ["model"]=model.Id, ["approvalPolicy"]=ask==null?"never":"on-request", ["sandbox"]=write ? "workspace-write" : "read-only" };
        if(reviewProject!=null)
        {
            // Keep the sandbox rooted at the private output directory even when a command runs in the real project.
            thread["config"]=new Dictionary<string,object> { ["shell_environment_policy.set"]=new {
                ORCHE_VERIFY_OUTPUT=cwd, ORCHE_VERIFY_PROJECT=reviewProject
            }};
        }
        if(resumeThread!=null)thread["threadId"]=resumeThread;
        var opened = await Request(resumeThread==null?"thread/start":"thread/resume", thread, ct);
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
        foreach(var pendingApproval in approvals.Values)CancelApproval(pendingApproval);
        LocalCli.Stop(process); await reader; process.Dispose();
    }
}
